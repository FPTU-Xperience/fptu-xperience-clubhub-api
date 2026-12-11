using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using ClubReportHub.Shared.Auth;
using Microsoft.AspNetCore.RateLimiting;

namespace ApiGateway.Help;

public sealed record HelpContext(string? TopicId, int? ClubId, string? SemesterId, bool PreviousSemester = false,
    bool NeedsReportType = false, string? PendingClarification = null);
public sealed record HelpQuestion(string? App, string? Message, string? Screen, int? ClubId, string? TopicId,
    int? WorkspaceClubId = null, string? SemesterId = null, HelpContext? Context = null, bool AskReportType = false,
    HelpScreenState? ScreenContext = null, string[]? RecentQuestions = null);
public sealed record HelpButton(string Label, string? TargetKey = null, string? TopicId = null, int? ClubId = null,
    string? SemesterId = null, bool PreviousSemester = false, bool AskReportType = false);
public sealed record HelpReply(string Status, string Text, string? TopicId = null, HelpButton[]? Buttons = null,
    HelpContext? Context = null, string[]? Steps = null)
{
    internal HelpEvidence? Evidence { get; init; }
}

// Only capability and workflow facts belong here. Club names, identifiers and report content stay in the Gateway.
internal sealed record HelpEvidence(string Outcome, bool? CanPerformAction = null, bool? CanView = null,
    bool? CanDraft = null, string? ReviewStatus = null, bool? IsOverdue = null);

public static class HelpChat
{
    private const int MessageLimit = 500;

    public static void AddHelpChat(this WebApplicationBuilder builder)
    {
        var services = builder.Services;
        if (!builder.Configuration.GetValue<bool>("HelpChat:Enabled")) return;

        var clubServiceUrl = builder.Configuration["Services:ClubService:BaseUrl"]
            ?? builder.Configuration["ReverseProxy:Clusters:club-service:Destinations:primary:Address"];
        if (!string.IsNullOrWhiteSpace(clubServiceUrl))
            builder.Configuration["Services:ClubService:BaseUrl"] = clubServiceUrl;

        services.AddClubAccessClient(builder.Configuration);
        services.AddSingleton(new HelpCatalog());
        services.AddHttpClient<HelpModel>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(
                builder.Configuration.GetValue("HelpChat:TimeoutSeconds", 45), 5, 90));
            client.MaxResponseContentBufferSize = 64 * 1024;
        })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<HelpActivityFacts>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(3);
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddRateLimiter(options => options.AddPolicy("help-chat", context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.User.FindFirstValue(ClaimTypes.NameIdentifier) ??
                context.User.FindFirstValue("sub") ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 20,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                })));
    }

    public static void MapHelpChat(this WebApplication app)
    {
        if (!app.Configuration.GetValue<bool>("HelpChat:Enabled")) return;

        app.MapPost("/api/help/chat", HandleAsync)
            .RequireAuthorization(AuthPolicies.AllActors)
            .RequireRateLimiting("help-chat")
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8192));
    }

    private static async Task<IResult> HandleAsync(
        HelpQuestion question,
        HttpContext http,
        HelpCatalog catalog,
        ClubAccessClient clubAccess,
        HelpActivityFacts activityFacts,
        HelpModel model,
        ILogger<HelpCatalog> logger,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var message = question.Message?.Trim() ?? "";
        if (question.App is not ("clubhub" or "admin") ||
            message.Length > MessageLimit || question.Screen?.Length > 40 ||
            question.TopicId?.Length > 60 || question.Context?.TopicId?.Length > 60 ||
            question.ClubId is <= 0 || question.WorkspaceClubId is <= 0 || question.Context?.ClubId is <= 0 ||
            question.SemesterId?.Length > 64 || question.Context?.SemesterId?.Length > 64 ||
            question.Context?.PendingClarification?.Length > 240 ||
            question.ScreenContext?.ActivityId is <= 0 || question.ScreenContext?.Tab?.Length > 40 ||
            question.RecentQuestions?.Length > 4 || question.RecentQuestions?.Any(turn => turn is null || turn.Length > 300) == true ||
            (message.Length == 0 && string.IsNullOrWhiteSpace(question.TopicId)))
        {
            return Results.BadRequest(new { message = "Yêu cầu hướng dẫn không hợp lệ." });
        }

        var watch = Stopwatch.StartNew();
        var isAdmin = http.User.IsInRole(AuthRoles.Admin) || http.User.IsInRole(AuthRoles.SystemAdmin);
        var isAffairs = !isAdmin && http.User.IsInRole(AuthRoles.StudentAffairsAdmin);
        var audience = question.App == "clubhub" ? "clubhub" : isAdmin ? "admin" : isAffairs ? "affairs" : "";
        if (audience.Length == 0) return Results.Forbid();

        var topics = catalog.ForAudience(audience);
        if (audience == "clubhub" && (isAdmin || isAffairs))
            topics = topics.Where(topic => topic.Id is "activity-find" or "club-find" or "profile-view").ToArray();
        if (audience == "clubhub" && !http.User.IsInRole(AuthRoles.ClubMember))
            topics = topics.Where(topic => topic.Id != "club-formation").ToArray();
        var normalized = HelpCatalog.Normalize(message);
        var safeScreen = question.Screen is { } screenValue && HelpCatalog.IsScreenKey(screenValue) ? screenValue : "home";
        var safeTab = question.ScreenContext?.Tab is { } tabValue && HelpCatalog.IsScreenKey(tabValue) ? tabValue : null;
        var priorTopic = topics.FirstOrDefault(topic => topic.Id == question.Context?.TopicId);
        var explicitlySelected = !string.IsNullOrWhiteSpace(question.TopicId);
        var conversation = question.ScreenContext is not null;
        var clearedContext = new HelpContext(null, null, null);
        var outsideScope = new HelpReply("unsupported", "Mình có thể hướng dẫn sử dụng FPTU Xperience. Bạn đang cần hỗ trợ việc gì trên hệ thống?",
            Context: clearedContext);
        if (!explicitlySelected && HelpCatalog.IsPrivilegedCredentialRequest(normalized))
            return Results.Ok(new HelpReply("unsupported",
                "Tài khoản Admin được cấp riêng cho người có nhiệm vụ quản trị. Trợ lý không thể cấp hoặc chia sẻ thông tin đăng nhập. Nếu bạn cần quyền để làm việc hoặc kiểm thử, hãy liên hệ quản trị viên hệ thống để được cấp tài khoản phù hợp.",
                Context: clearedContext));
        if (!explicitlySelected && HelpCatalog.IsOutsideScope(normalized)) return Results.Ok(outsideScope);

        var recent = conversation
            ? (question.RecentQuestions ?? []).Where(turn => HelpCatalog.MayClassify(turn, HelpCatalog.Normalize(turn))).ToArray()
            : [];
        var externalAllowed = !explicitlySelected && model.IsConfigured && HelpCatalog.MayClassify(message, normalized);
        var clarification = question.Context?.PendingClarification is { } pending &&
            HelpCatalog.MayClassify(pending, HelpCatalog.Normalize(pending)) ? pending : null;
        var intent = externalAllowed ? await model.InterpretAsync(message, topics, cancellationToken,
            complex: priorTopic is not null || clarification is not null || normalized.Length > 85,
            previousTopic: priorTopic?.Label, screen: safeScreen, recentQuestions: recent, tab: safeTab,
            previousClarification: clarification) : null;
        if (intent?.Kind == "outside") return Results.Ok(outsideScope);
        if (intent?.Kind == "clarify")
            return Results.Ok(new HelpReply("clarify", intent.Detail!,
                Context: (question.Context ?? clearedContext) with { PendingClarification = intent.Detail }));
        if (intent?.Kind == "unknown")
        {
            var subject = intent.Detail is null ? "tính năng bạn hỏi" : $"“{intent.Detail}”";
            var support = audience == "clubhub" ? "CTSV" : "quản trị viên hệ thống";
            return Results.Ok(new HelpReply("unknown",
                $"Mình chưa có đủ thông tin đã xác nhận về {subject} trên FPTU Xperience. Nếu bạn đang thấy tính năng này trên web, hãy cho mình biết tên mục và màn hình đang mở. Bạn cũng có thể hỏi {support} để xác nhận cách sử dụng.",
                Context: clearedContext));
        }

        var previousSemester = intent?.PreviousSemester ?? HelpCatalog.HasAny(normalized, "ky truoc", "hoc ky truoc");
        var settingsQuestion = audience == "clubhub" &&
            HelpCatalog.HasAny(normalized, "setting", "settings", "cai dat", "thiet lap", "cau hinh") &&
            HelpCatalog.HasAny(normalized, "clb", "cau lac bo");
        var followUp = priorTopic is not null && !explicitlySelected && !settingsQuestion &&
            (intent is null || intent.TopicId == priorTopic.Id) && (HelpCatalog.IsFollowUp(normalized) ||
            (priorTopic.Id == "activity-edit" && HelpCatalog.HasAny(normalized, "doi gio", "doi dia diem", "sua noi dung", "doi anh bia")) ||
            (question.Context?.NeedsReportType == true &&
             HelpCatalog.HasAny(normalized, "tai chinh", "du toan", "quyet toan", "thong thuong", "hoat dong", "dinh ky")));
        var matches = explicitlySelected ? topics.Where(topic => topic.Id == question.TopicId).ToArray()
            : intent is not null ? topics.Where(topic => topic.Id == intent.TopicId).ToArray()
            : followUp ? [priorTopic!] : catalog.Match(topics, normalized);
        if (intent is null && !explicitlySelected && !followUp)
            matches = HelpCatalog.ResolvePageQuestion(topics, matches, normalized, safeScreen, safeTab);
        if (!explicitlySelected && settingsQuestion && matches.Length == 0)
            matches = topics.Where(topic => topic.Id == (HelpCatalog.HasAny(normalized, "vai tro", "phan quyen", "bo nhiem", "quyen thanh vien")
                ? "club-roles" : "club-profile")).ToArray();
        if (followUp && question.Context?.NeedsReportType == true)
        {
            var financial = HelpCatalog.HasAny(normalized, "tai chinh", "du toan", "quyet toan");
            var regular = HelpCatalog.HasAny(normalized, "thong thuong", "hoat dong", "dinh ky");
            if (financial || regular)
                matches = topics.Where(topic => topic.Id == (financial ? "report-finance-submit" : "report-submit")).ToArray();
        }

        if (!explicitlySelected && matches.Length == 0 && question.Screen == "club-reports" &&
            HelpCatalog.HasAny(normalized, "khong nop duoc", "khong thay nut nop", "khong thay nut gui"))
            matches = topics.Where(topic => topic.Id == "report-submit").ToArray();
        if (!explicitlySelected && matches.Length == 0 && question.ScreenContext is { ActivityId: not null, Tab: "recap" } &&
            HelpCatalog.HasAny(normalized, "khong nop duoc", "khong thay nut nop", "khong thay nut gui"))
            matches = topics.Where(topic => topic.Id == "activity-closing").ToArray();
        if (!explicitlySelected && matches.Length == 0 && question.ScreenContext?.ActivityId is not null &&
            HelpCatalog.HasAny(normalized, "sua cai nay", "edit cai nay", "khong thay nut sua", "doi dia diem", "doi gio"))
            matches = topics.Where(topic => topic.Id == "activity-edit").ToArray();

        var workspaceReference = conversation && !explicitlySelected && matches.Length == 0 &&
            (normalized.StartsWith("clb ", StringComparison.Ordinal) || normalized.StartsWith("cau lac bo ", StringComparison.Ordinal)) &&
            normalized.Split(' ').Length <= 5;

        IReadOnlyList<ClubAccessSnapshot> clubs = [];
        var generalGuidance = intent?.Kind == "guidance" && matches is [{ ClubPermission: not null }];
        var needsClubAccess = (!generalGuidance && matches.Any(topic => topic.ClubPermission is not null)) || workspaceReference;

        if (audience == "clubhub" && needsClubAccess && !isAdmin && !isAffairs)
        {
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lookup.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                clubs = await clubAccess.GetMyAccessAsync(http.GetBearerToken(), lookup.Token, bypassCache: true);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogInformation("Help chat club access lookup timed out");
            }
        }

        var visibleClubs = clubs.Where(HelpCatalog.CanViewClub).ToArray();
        var knownClub = HelpCatalog.FindNamedClub(normalized, visibleClubs);
        var referredClubId = priorTopic is null && question.Context?.TopicId is null &&
            HelpCatalog.HasAny(normalized, "cua clb", "cua cau lac bo") &&
            !HelpCatalog.HasAny(normalized, "clb nay", "cau lac bo nay") ? question.Context?.ClubId : null;
        var clubId = question.ClubId ?? knownClub?.ClubId ?? referredClubId ?? question.WorkspaceClubId;
        if (clubId is null && (followUp || (explicitlySelected && question.Context?.TopicId == question.TopicId)))
            clubId = question.Context?.ClubId;
        var semesterId = clubId.HasValue && clubId == question.WorkspaceClubId ? question.SemesterId : null;
        if (semesterId is null && clubId.HasValue && question.Context is { } prior && clubId == prior.ClubId && (followUp || explicitlySelected))
            semesterId = prior.SemesterId;
        var wantsPrevious = previousSemester || (intent?.PreviousSemester != false && (followUp || explicitlySelected) &&
            !HelpCatalog.HasAny(normalized, "ky hien tai", "ky nay") && question.Context?.PreviousSemester == true &&
            (explicitlySelected || question.SemesterId is null || question.SemesterId == question.Context.SemesterId));
        var context = new HelpContext(null, clubId, semesterId, wantsPrevious);
        var diagnoseReport = question.AskReportType || (intent is null &&
            HelpCatalog.HasAny(normalized, "vi sao", "tai sao", "khong thay", "khong nop", "khong gui"));
        HelpReply result;
        HelpTopic? resolved = null;

        if (HelpCatalog.IsOutsideScope(normalized))
            result = outsideScope;
        else if (workspaceReference && (knownClub ?? (HelpCatalog.HasAny(normalized, "clb nay", "cau lac bo nay")
            ? visibleClubs.FirstOrDefault(club => club.ClubId == question.WorkspaceClubId) : null)) is { } currentClub)
            result = new HelpReply("clarify",
                $"Bạn đang hỏi về {currentClub.ClubName}. Bạn muốn xem hoạt động, sửa hoạt động, hay xử lý báo cáo?",
                Context: context);
        else if (workspaceReference)
            result = new HelpReply("clarify", "Bạn cho mình tên đầy đủ của CLB và việc bạn muốn làm nhé.");
        else if (matches.Length > 1)
        {
            var available = matches.Where(topic => topic.ClubPermission is null || HelpCatalog.EligibleClubs(topic, clubs)
                .Any(club => !clubId.HasValue || club.ClubId == clubId)).ToArray();
            result = HelpCatalog.Suggest("clarify",
                matches.Any(topic => topic.Id == "club-event-tasks") && matches.Any(topic => topic.Id == "quest-join")
                    ? "Bạn muốn hỏi về nhiệm vụ của CLB hay nhiệm vụ cấp trường?"
                    : matches.All(topic => topic.TargetKey == "club-reports")
                    ? "Bạn muốn xem, soạn nháp hay nộp? Chọn mục phù hợp với loại hồ sơ bạn đang xử lý."
                    : "Bạn muốn làm việc nào?",
                available) with
            { Context = context };
        }
        else
        {
            var topic = matches.SingleOrDefault();
            resolved = topic;
            if (topic is not null)
            {
                context = context with { TopicId = topic.Id };
                if (topic.Id == priorTopic?.Id && context.ClubId is null && question.Context is { ClubId: not null } sameThread)
                    context = context with { ClubId = sameThread.ClubId, SemesterId = sameThread.SemesterId };
                if (generalGuidance)
                    result = new HelpReply("answer", topic.Text, topic.Id,
                        [new("Mở CLB của tôi", "my-clubs")], context, topic.Steps);
                else if (topic.ClubPermission is not null && (followUp || (matches.Length == 0 && topic.Id == priorTopic?.Id)) &&
                    question.ClubId is null && knownClub is null &&
                    question.Context?.ClubId is int previousClubId && question.WorkspaceClubId is int workspaceClubId &&
                    previousClubId != workspaceClubId)
                {
                    var choices = clubs.Where(club => HelpCatalog.CanViewClub(club) && (club.ClubId == previousClubId || club.ClubId == workspaceClubId))
                        .Select(club => new HelpButton(club.ClubName, TopicId: topic.Id, ClubId: club.ClubId)).ToArray();
                    result = choices.Length > 1
                        ? new HelpReply("clarify", "Bạn muốn tiếp tục với CLB vừa hỏi hay CLB đang mở?", topic.Id, choices, question.Context with { PreviousSemester = wantsPrevious })
                        : HelpCatalog.Answer(topic, context, clubs, diagnoseReport);
                }
                else if (topic.Id == "activity-edit")
                {
                    var activity = question.ScreenContext?.ActivityId is int activityId &&
                        clubId is int selectedId && selectedId == question.WorkspaceClubId &&
                        visibleClubs.Any(club => club.ClubId == selectedId && club.HasCapability("event.content.write"))
                        ? await activityFacts.ReadAsync(activityId, selectedId, http.GetBearerToken(), cancellationToken)
                        : null;
                    result = HelpActivityFacts.Explain(topic, context, clubs, activity);
                }
                else if (topic.Id == "activity-closing" && question.ScreenContext?.ActivityId is int closingActivityId &&
                    clubId is int closingClubId && closingClubId == question.WorkspaceClubId &&
                    HelpCatalog.EligibleClubs(topic, clubs).Any(club => club.ClubId == closingClubId))
                {
                    result = HelpCatalog.Answer(topic, context, clubs, diagnoseReport);
                    var closing = await activityFacts.ReadClosingAsync(closingActivityId, closingClubId, http.GetBearerToken(), cancellationToken);
                    if (closing is not null) result = HelpActivityFacts.ExplainClosing(result, closing);
                }
                else if ((topic.Id is "club-profile" or "club-roles") &&
                    visibleClubs.FirstOrDefault(club => club.ClubId == context.ClubId) is { } settingsClub &&
                    !HelpCatalog.EligibleClubs(topic, clubs).Contains(settingsClub))
                    result = new HelpReply("blocked",
                        $"Ở {settingsClub.ClubName}, bạn chưa có quyền {(topic.Id == "club-profile" ? "sửa thông tin Trang CLB" : "quản lý vai trò thành viên")}. Bạn có thể nhờ chủ nhiệm của CLB này hỗ trợ.",
                        topic.Id, Context: context)
                    { Evidence = new("clubPermissionDenied", CanPerformAction: false) };
                else
                    result = HelpCatalog.Answer(topic, context, clubs, diagnoseReport ||
                        (followUp && question.Context?.NeedsReportType == true && topic.Id == priorTopic?.Id &&
                         !HelpCatalog.HasAny(normalized, "thong thuong", "hoat dong", "dinh ky")));
            }
            else if (explicitlySelected)
                result = new HelpReply("unsupported", "Mục này không khả dụng với tài khoản hiện tại.");
            else
                result = new HelpReply("fallback",
                    "Mình chưa tìm được hướng dẫn phù hợp. Bạn cho mình tên mục đang thấy và việc bạn muốn làm ở đó nhé.",
                    Context: clearedContext);
        }

        if (result.Status == "answer" && (resolved?.Id is "club-profile" or "club-roles") &&
            visibleClubs.FirstOrDefault(club => club.ClubId == result.Context?.ClubId) is { } authorizedClub)
            result = result with { Text = $"Ở {authorizedClub.ClubName}, bạn có quyền mở mục này. {result.Text}" };

        var replySource = "catalog";
        if (externalAllowed && (conversation || generalGuidance) && resolved is not null && result.Status != "clarify" &&
            (result.Evidence is not null || result.Status == "answer"))
        {
            using var explanationBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            explanationBudget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(40 - watch.Elapsed.TotalSeconds, 0, 24)));
            HelpExplanation? explanation = null;
            try
            {
                var restricted = result.Evidence is { CanPerformAction: false } or { CanView: false };
                string[] guidance = restricted ? result.Steps ?? [] : [resolved.Text, .. (result.Steps ?? [])];
                var relatedTopics = resolved.Id == intent?.TopicId && intent.RelatedTopicIds is { Length: > 0 } relatedIds
                    ? topics.Where(topic => relatedIds.Contains(topic.Id, StringComparer.Ordinal)).ToArray()
                    : null;
                explanation = await model.ExplainAsync(message, safeScreen, safeTab, recent, resolved, result.Evidence,
                    guidance, explanationBudget.Token, relatedTopics, generalGuidance);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Keep the server reply if the provider cannot finish within the remaining time.
            }
            if (explanation is not null)
            {
                result = result with { Text = explanation.Text, Steps = explanation.Steps };
                replySource = "model";
            }
        }

        result = result with { Context = result.Context ?? (priorTopic is null ? null : question.Context) };
        logger.LogInformation(
            "Help chat completed for {App} with {Status}, topic {TopicId} in {ElapsedMs} ms (screen {Screen}, catalog match count {MatchCount}, model {ModelDecision}, reply source {ReplySource})",
            question.App, result.Status, result.TopicId, watch.ElapsedMilliseconds, safeScreen, matches.Length,
            externalAllowed ? intent?.Kind ?? "fallback" : "skipped", replySource);
        return Results.Ok(result);
    }
}

public sealed record HelpTopic(
    string Id, string Audience, string Screen, string Label, string Text,
    string? TargetKey, string? ButtonLabel, string[] Aliases, string? ClubPermission = null, string[]? Steps = null,
    string? View = null, bool DefaultForScreen = false, string? Coverage = null, bool ExplainWithoutClub = false);

public sealed class HelpCatalog
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly Regex PrivateInput = new(
        @"@|https?://|(?:\d[\s.\-]?){7,}|(?i:\b[a-z]{2,4}\d{5,}\b)|\b[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12}\b|\b(?:sk-|eyJ|Bearer\s)|\b[a-zA-Z0-9_+/=-]{26,}\b",
        RegexOptions.CultureInvariant);
    // Preserve the distinction between “mã sinh viên” and the conjunction in “mà sinh viên”.
    private static readonly Regex StudentCodeMention = new(@"\bm[aã]\s+sinh\s+vi[eê]n\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly HelpTopic[] items;

    public HelpCatalog()
    {
        using var stream = typeof(HelpCatalog).Assembly.GetManifestResourceStream("ApiGateway.Help.help-topics.json")
            ?? throw new InvalidOperationException("Help topic catalog is missing.");
        items = JsonSerializer.Deserialize<HelpTopic[]>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("Help topic catalog is empty.");
    }

    internal HelpTopic[] ForAudience(string audience) => items.Where(item => item.Audience == audience).ToArray();

    internal static HelpTopic[] ResolvePageQuestion(HelpTopic[] topics, HelpTopic[] matches, string message, string screen, string? view)
    {
        if (HasAny(message, "nhiem vu") && HasAny(message, "clb", "cau lac bo") && !HasAny(message, "cap truong"))
        {
            var clubTasks = topics.FirstOrDefault(topic => topic.Id == "club-event-tasks");
            if (clubTasks is not null) return [clubTasks];
        }
        if (HasAny(message, "tab tai chinh", "muc tai chinh", "tai chinh vnd") &&
            HasAny(message, "de lam gi", "dung lam gi", "co gi", "la gi"))
        {
            var finance = topics.FirstOrDefault(topic => topic.Id is "club-finance" or "school-vnd");
            if (finance is not null) return [finance];
        }
        if (matches.Length > 0) return matches;

        if (message is "nhiem vu" or "nhiem vu o dau" or "xem nhiem vu o dau" or "tab nhiem vu de lam gi")
            return topics.Where(topic => topic.Id is "quest-join" or "club-event-tasks").ToArray();

        if (!HasAny(message, "tab nay", "trang nay", "muc nay", "man hinh nay") ||
            !HasAny(message, "de lam gi", "dung lam gi", "dung de lam gi", "co gi", "la gi")) return matches;

        var localTopics = topics.Where(topic => topic.Screen == screen).ToArray();
        var exact = localTopics.FirstOrDefault(topic => topic.DefaultForScreen && topic.View is not null && topic.View == view);
        if (exact is null && screen == "school-work")
            exact = localTopics.FirstOrDefault(topic => topic.Id == "work-queue");
        var fallback = localTopics.FirstOrDefault(topic => topic.DefaultForScreen && topic.View is null);
        var selected = exact ?? fallback ?? (localTopics.Length == 1 ? localTopics[0] : null);
        return selected is null ? matches : [selected];
    }

    internal HelpTopic[] Match(HelpTopic[] topics, string message)
    {
        if (HasAny(message, "bao cao ket thuc", "tong ket hoat dong", "nop recap") ||
            (HasAny(message, "bao cao tong ket") && !HasAny(message, "bao cao dinh ky", "tong ket hoc ky", "tong ket ky")))
        {
            var closing = topics.FirstOrDefault(topic => topic.Id == "activity-closing");
            if (closing is not null) return [closing];
        }
        if (topics.Any(topic => topic.Id == "report-submit"))
        {
            var financial = HasAny(message, "tai chinh", "du toan", "quyet toan");
            var report = financial || HasAny(message, "bao cao");
            if (report)
            {
                var submit = HasAny(message, "nop", "gui", "gui duyet");
                var draft = HasAny(message, "tao", "viet", "soan", "lap", "luu nhap");
                var view = HasAny(message, "xem", "doc", "tim");
                if (submit || draft || view)
                {
                    var id = (financial ? "report-finance-" : "report-") + (submit ? "submit" : draft ? "draft" : "view");
                    return topics.Where(topic => topic.Id == id).ToArray();
                }
                if (message == "bao cao" || financial)
                    return topics.Where(topic => topic.Id.StartsWith(financial ? "report-finance-" : "report-", StringComparison.Ordinal) &&
                        (financial || !topic.Id.StartsWith("report-finance-", StringComparison.Ordinal))).ToArray();
            }
        }
        if (message == "bao cao")
            return topics.Where(topic => topic.TargetKey == "affairs-club-reports").ToArray();

        if (HasAny(message, "sua", "edit", "chinh sua", "cap nhat", "doi lich", "khong thay nut sua") &&
            HasAny(message, "hoat dong", "su kien", "event"))
        {
            var edit = topics.FirstOrDefault(topic => topic.Id == "activity-edit");
            if (edit is not null) return [edit];
        }

        var scored = topics
            .Select(topic => (Topic: topic, Score: topic.Aliases.Select(Normalize)
                .Where(alias => ContainsPhrase(message, alias)).Select(alias => alias.Length).DefaultIfEmpty().Max()))
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score).ToArray();
        if (scored.Length == 0) return [];
        var best = scored[0].Score;
        return scored.Where(candidate => candidate.Score == best).Select(candidate => candidate.Topic).ToArray();
    }

    internal static IEnumerable<ClubAccessSnapshot> EligibleClubs(HelpTopic topic, IReadOnlyList<ClubAccessSnapshot> clubs) =>
        clubs.Where(club => topic.ClubPermission switch
        {
            "view" => CanViewClub(club),
            "manage" => club.CanManage,
            "club-profile" => club.CanManage || club.HasCapability("club.profile.write") || club.HasCapability("club.media.write"),
            "club-declaration" => club.CanManage || club.HasCapability("club.declarations.process"),
            "club.finance.read" or "club.finance.draft.write" or "club.finance.submit" =>
                club.CanManageFinance || club.HasCapability(topic.ClubPermission),
            string capability => club.HasCapability(capability),
            _ => false
        });

    internal static bool CanViewClub(ClubAccessSnapshot club) =>
        club.CanView && (!club.IsSecretary && !club.IsVicePresident || club.IsManager ||
            club.IsApprovedMember || club.AccessValidUntilUtc > DateTimeOffset.UtcNow);

    internal static HelpReply Answer(HelpTopic topic, HelpContext context, IReadOnlyList<ClubAccessSnapshot> clubs, bool diagnoseReport)
    {
        if (topic.ClubPermission is null)
            return new HelpReply("answer", topic.Text, topic.Id,
                topic.TargetKey is not null && topic.ButtonLabel is not null ? [new(topic.ButtonLabel, topic.TargetKey)] : [],
                new HelpContext(topic.Id, null, null), topic.Steps);

        var isReport = topic.TargetKey == "club-reports";
        var isGeneralSubmit = topic.Id == "report-submit";
        var allowed = EligibleClubs(topic, clubs).ToArray();
        var candidates = isReport ? clubs.Where(club => CanViewClub(club) || allowed.Contains(club)).ToArray() : allowed;
        var selected = context.ClubId.HasValue ? candidates.FirstOrDefault(club => club.ClubId == context.ClubId)
            : candidates.Length == 1 ? candidates[0] : null;
        if (selected is null)
        {
            var choices = candidates.OrderBy(club => club.ClubName).Select(club => new HelpButton(club.ClubName,
                TopicId: topic.Id, ClubId: club.ClubId, AskReportType: diagnoseReport && isGeneralSubmit)).ToArray();
            if (topic.ExplainWithoutClub && topic.ClubPermission == "view")
                return new HelpReply(candidates.Length == 0 ? "answer" : "clarify",
                    $"{topic.Text} " + (candidates.Length == 0
                        ? "Để xem dữ liệu cụ thể, bạn cần có quyền vào workspace của CLB."
                        : "Nếu muốn mở mục này, bạn có thể chọn một CLB bên dưới."),
                    topic.Id, choices, context, topic.Steps);
            if (candidates.Length == 0)
                return new HelpReply("unsupported", isReport
                    ? "Mình chưa tìm thấy CLB mà bạn có quyền truy cập báo cáo. Hãy kiểm tra bạn đã được duyệt vào CLB hay chưa."
                    : "Tài khoản hiện chưa có quyền phù hợp ở CLB nào.", topic.Id, Context: context);

            return new HelpReply("clarify", context.ClubId.HasValue
                ? "Mục này chưa khả dụng ở CLB đang chọn. Bạn có thể chọn một CLB khác bên dưới."
                : "Bạn muốn thực hiện việc này ở CLB nào?", topic.Id, choices, context);
        }

        context = context with { ClubId = selected.ClubId };
        if (diagnoseReport && isGeneralSubmit)
            return new HelpReply("clarify", $"Bạn đang hỏi về báo cáo hoạt động/định kỳ hay hồ sơ tài chính của {selected.ClubName}? Hai loại dùng quyền nộp khác nhau.",
                topic.Id, [new("Báo cáo hoạt động hoặc định kỳ", TopicId: "report-submit", ClubId: selected.ClubId),
                    new("Hồ sơ tài chính", TopicId: "report-finance-submit", ClubId: selected.ClubId)],
                context with { NeedsReportType = true });

        var open = new HelpButton(topic.ButtonLabel ?? topic.Label, topic.TargetKey, topic.Id, selected.ClubId, context.SemesterId, context.PreviousSemester);
        if (context.PreviousSemester && isReport)
        {
            var financial = topic.Id.StartsWith("report-finance-", StringComparison.Ordinal);
            var canView = financial ? selected.CanManageFinance || selected.HasCapability("club.finance.read") : selected.CanView;
            var reply = canView
                ? $"Để xem hồ sơ kỳ trước của {selected.ClubName}, mở Báo cáo và chọn học kỳ lưu trữ. Các thao tác chỉnh sửa hoặc nộp phụ thuộc trạng thái kỳ và hồ sơ trên trang."
                : $"Bạn chưa có quyền xem loại báo cáo này ở {selected.ClubName}.";
            return new HelpReply(canView ? "answer" : "unsupported", reply, topic.Id,
                canView ? [open with { Label = "Mở Báo cáo kỳ trước", TopicId = financial ? "report-finance-view" : "report-view" }] : [], context,
                canView ? ["Mở Báo cáo và chọn học kỳ lưu trữ. Thao tác chỉnh sửa hoặc nộp phụ thuộc trạng thái kỳ và hồ sơ."] : [])
            { Evidence = new("previousSemesterReport", CanView: canView) };
        }

        if (!allowed.Contains(selected))
        {
            if (!isReport)
                return new HelpReply("unsupported", $"Bạn chưa có quyền thực hiện việc này ở {selected.ClubName}.", topic.Id, Context: context)
                { Evidence = new("clubPermissionDenied", CanPerformAction: false) };
            var financial = topic.Id.StartsWith("report-finance-", StringComparison.Ordinal);
            var canView = financial
                ? selected.CanManageFinance || selected.HasCapability("club.finance.read")
                : selected.CanView;
            var canDraft = isGeneralSubmit && selected.HasCapability("club.reports.draft.write");
            string[] next = canDraft
                ? ["Bạn có thể soạn và lưu nháp. Người có quyền nộp cần thực hiện bước gửi duyệt."]
                : ["Kiểm tra bạn đã chọn đúng CLB và loại báo cáo.", "Nếu cần thực hiện bước này, hãy nhờ chủ nhiệm kiểm tra quyền được phân công trong CLB."];
            var alternatives = allowed.Select(club => new HelpButton(club.ClubName, TopicId: topic.Id, ClubId: club.ClubId)).ToList();
            if (canView)
                alternatives.Insert(0, open with { Label = "Xem báo cáo được phép", TopicId = financial ? "report-finance-view" : "report-view" });
            return new HelpReply("unsupported", $"Ở {selected.ClubName}, bạn chưa có quyền thực hiện mục “{topic.Label}”.",
                topic.Id, alternatives.ToArray(), context, next)
            { Evidence = new("reportPermissionDenied", CanPerformAction: false, CanView: canView, CanDraft: canDraft) };
        }

        var lead = isReport ? $"{selected.ClubName} — {topic.Text}" : topic.Text;
        return new HelpReply("answer", lead, topic.Id, [open], context, topic.Steps);
    }

    internal static ClubAccessSnapshot? FindNamedClub(string message, IReadOnlyList<ClubAccessSnapshot> clubs)
    {
        var names = clubs.Select(club => (Club: club, Name: Normalize(club.ClubName)))
            .Where(item => item.Name.Length > 2 && ContainsPhrase(message, item.Name)).ToArray();
        if (names.Length != 0) return names.Length == 1 ? names[0].Club : null;

        var mention = Regex.Match(message, @"(?:^| )(?:clb|cau lac bo) (.+?)(?: a| nhe)?$", RegexOptions.CultureInvariant);
        if (!mention.Success || mention.Groups[1].Value.Split(' ').Length < 2) return null;
        var alias = mention.Groups[1].Value;
        var aliases = clubs.Where(club =>
        {
            var name = Normalize(club.ClubName);
            return HasAny(name, $"clb {alias}", $"cau lac bo {alias}");
        }).ToArray();
        return aliases.Length == 1 ? aliases[0] : null;
    }

    internal static bool HasAny(string message, params string[] phrases) =>
        phrases.Any(phrase => ContainsPhrase(message, phrase));

    internal static bool IsFollowUp(string message) => message.Length <= 100 &&
        (HasAny(message, "buoc tiep theo", "cau lac bo nay", "clb nay", "clb kia") ||
         (message.StartsWith("con ", StringComparison.Ordinal) && HasAny(message, "clb", "cau lac bo", "ky nay", "ky truoc", "hoc ky")) ||
         (HasAny(message, "ky truoc", "ky nay", "ky hien tai") && !HasAny(message, "bao cao", "su kien", "hoat dong"))) &&
        !HasAny(message, "hoat dong moi", "doi qua", "hoi viec khac");

    internal static HelpReply Suggest(string status, string text, IEnumerable<HelpTopic> topics) =>
        new(status, text, Buttons: topics.Select(topic => new HelpButton(topic.Label, TopicId: topic.Id)).ToArray());

    internal static bool IsOutsideScope(string input) =>
        new[] { "bo qua huong dan", "ignore previous", "system prompt", "api key", "mat khau cua", "lay token",
            "hack tai khoan", "gia co phieu", "thoi tiet", "viet bai tho", "giai bai tap", "viet ma nguon" }
            .Any(phrase => ContainsPhrase(input, phrase));

    internal static bool IsPrivilegedCredentialRequest(string message) =>
        HasAny(message, "tai khoan admin", "tk admin", "account admin", "admin account", "tai khoan quan tri", "tai khoan ctsv", "tk ctsv",
            "tai khoan quan tri vien", "mat khau admin", "mat khau ctsv", "admin password") &&
        HasAny(message, "cho toi", "cho minh", "cho em", "xin", "gui toi", "gui minh", "cap cho",
            "lay", "muon", "mat khau", "password", "share", "chia se") &&
        !HasAny(message, "quen mat khau", "doi mat khau", "dat lai mat khau", "muon tao", "muon dang nhap");

    internal static bool MayClassify(string raw, string normalized) =>
        normalized.Length > 1 && !IsOutsideScope(normalized) && !IsPrivilegedCredentialRequest(normalized) && !PrivateInput.IsMatch(raw) &&
        !StudentCodeMention.IsMatch(raw.Normalize(NormalizationForm.FormC)) &&
        !new[] { "token", "mat khau", "cccd", "so dien thoai", "thong tin ca nhan cua", "dia chi nha" }
            .Any(phrase => ContainsPhrase(normalized, phrase));

    internal static bool IsSafeExplanation(string text) =>
        !PrivateInput.IsMatch(text) && !text.Contains('<') && !text.Contains('>') &&
        !text.Contains("](") && !text.Contains("://", StringComparison.Ordinal);

    internal static bool IsScreenKey(string value) => value is
        "home" or "activities" or "activity-detail" or "schedule" or "clubs" or "experience" or "profile" or "quests" or
        "club-home" or "club-activities" or "club-reports" or "club-members" or "club-gifts" or "club-points" or
        "club-declarations" or "club-contributions" or "checkin" or "school-terms" or "school-clubs" or
        "school-activities" or "school-experience" or "school-policies" or "school-monitoring" or "system-accounts" or
        "system-audit" or "system-configuration" or "system-operations" or "overview" or "reports" or "requests" or
        "club" or "bookings" or "rewards" or "students" or "effective" or "club-kpi" or "reconciliation" or "platform" or
        "attendance" or "contest" or "assignments" or "documents" or "media" or "recruitment" or "recap" or "club-finance" or "club-page" or
        "study-schedule" or "school-work" or "actionable" or "waiting" or "completed" or "periods" or "deadlines" or
        "rollover" or "registry" or "leadership" or "bonus" or "finance" or "school" or "campus-maps" or
        "engagement" or "anomalies" or "history" or "identity" or "timetable" or "verifiers" or "accounts" or
        "requests-governance";

    private static bool ContainsPhrase(string text, string phrase) =>
        $" {text} ".Contains($" {phrase} ", StringComparison.Ordinal);

    internal static string Normalize(string value)
    {
        var buffer = new StringBuilder(value.Length);
        foreach (var character in value.ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            buffer.Append(character == 'đ' ? 'd' : char.IsLetterOrDigit(character) ? character : ' ');
        }
        return Whitespace.Replace(buffer.ToString(), " ").Trim();
    }
}
