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

public sealed record HelpQuestion(string? App, string? Message, string? Screen, int? ClubId, string? TopicId);
public sealed record HelpButton(string Label, string? TargetKey = null, string? TopicId = null, int? ClubId = null);
public sealed record HelpReply(string Status, string Text, string? TopicId = null, HelpButton[]? Buttons = null);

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
            client.Timeout = TimeSpan.FromSeconds(5);
            client.MaxResponseContentBufferSize = 64 * 1024;
        })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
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
        HelpModel model,
        ILogger<HelpCatalog> logger,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var message = question.Message?.Trim() ?? "";
        if (question.App is not ("clubhub" or "admin") ||
            message.Length > MessageLimit || question.Screen?.Length > 40 ||
            question.TopicId?.Length > 60 || question.ClubId is <= 0 ||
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
        var matches = catalog.Match(topics, normalized);
        var explicitlySelected = !string.IsNullOrWhiteSpace(question.TopicId);
        var externalAllowed = !explicitlySelected && matches.Length == 0 &&
            model.IsConfigured && HelpCatalog.MayClassify(message, normalized);

        IReadOnlyList<ClubAccessSnapshot> clubs = [];
        var needsClubAccess = explicitlySelected
            ? topics.Any(topic => topic.Id == question.TopicId && topic.ClubPermission is not null)
            : matches.Any(topic => topic.ClubPermission is not null) || externalAllowed;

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

        var notAllowed = new HelpReply("unsupported", "Mình chưa thể mở mục này với quyền hiện tại của bạn.");
        var outsideScope = new HelpReply("unsupported", "Mình chỉ hướng dẫn cách dùng FPTU Xperience. Bạn có thể hỏi cách tìm một mục, đăng ký hoạt động hoặc thực hiện một bước trên web.");
        var eligible = topics.Where(topic => topic.ClubPermission is null ||
            HelpCatalog.EligibleClubs(topic, clubs).Any()).ToArray();
        HelpReply result;

        if (explicitlySelected)
        {
            var topic = eligible.FirstOrDefault(topic => topic.Id == question.TopicId);
            result = topic is null ? notAllowed : HelpCatalog.Answer(topic, question.ClubId, clubs);
        }
        else if (HelpCatalog.IsOutsideScope(normalized))
        {
            result = outsideScope;
        }
        else if (matches.Length > 0)
        {
            var available = matches.Where(eligible.Contains).ToArray();
            result = available.Length switch
            {
                0 => notAllowed,
                1 => HelpCatalog.Answer(available[0], question.ClubId, clubs),
                _ => HelpCatalog.Suggest("clarify", "Bạn muốn làm việc nào?", available)
            };
        }
        else
        {
            var chosen = externalAllowed ? await model.ChooseAsync(message, eligible, cancellationToken) : null;
            var topic = eligible.FirstOrDefault(candidate => candidate.Id == chosen);
            var suggestions = eligible.Where(candidate => candidate.Screen == question.Screen)
                .Concat(eligible.Where(candidate => candidate.ClubPermission is null))
                .Distinct().Take(4);
            result = topic is not null ? HelpCatalog.Answer(topic, question.ClubId, clubs)
                : chosen == "unsupported" ? outsideScope
                : HelpCatalog.Suggest(chosen == "clarify" ? "clarify" : "fallback",
                    "Bạn muốn tìm mục nào? Hãy chọn một mục bên dưới hoặc mô tả cụ thể hơn.", suggestions);
        }

        logger.LogInformation("Help chat completed for {App} with {Status}, topic {TopicId} in {ElapsedMs} ms",
            question.App, result.Status, result.TopicId, watch.ElapsedMilliseconds);
        return Results.Ok(result);
    }
}

public sealed record HelpTopic(
    string Id, string Audience, string Screen, string Label, string Text,
    string TargetKey, string ButtonLabel, string[] Aliases, string? ClubPermission = null);

public sealed class HelpCatalog
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly Regex PrivateInput = new(
        @"@|https?://|(?:\d[\s.\-]?){7,}|(?i:\b[a-z]{2,4}\d{5,}\b)|\b[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12}\b|\b(?:sk-|eyJ|Bearer\s)|\b[a-zA-Z0-9_+/=-]{26,}\b",
        RegexOptions.CultureInvariant);
    private readonly HelpTopic[] items;

    public HelpCatalog()
    {
        using var stream = typeof(HelpCatalog).Assembly.GetManifestResourceStream("ApiGateway.Help.help-topics.json")
            ?? throw new InvalidOperationException("Help topic catalog is missing.");
        items = JsonSerializer.Deserialize<HelpTopic[]>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("Help topic catalog is empty.");
    }

    internal HelpTopic[] ForAudience(string audience) => items.Where(item => item.Audience == audience).ToArray();

    internal HelpTopic[] Match(HelpTopic[] topics, string message)
    {
        if (message == "bao cao")
            return topics.Where(topic => topic.TargetKey is "club-reports" or "affairs-club-reports").ToArray();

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
            "view" => club.CanView && (!club.IsSecretary && !club.IsVicePresident || club.IsManager ||
                club.IsApprovedMember || club.AccessValidUntilUtc > DateTimeOffset.UtcNow),
            "manage" => club.CanManage,
            string capability => club.HasCapability(capability),
            _ => false
        });

    internal static HelpReply Answer(HelpTopic topic, int? clubId, IReadOnlyList<ClubAccessSnapshot> clubs)
    {
        if (topic.ClubPermission is null)
            return new HelpReply("answer", topic.Text, topic.Id, [new(topic.ButtonLabel, topic.TargetKey)]);

        var allowedClubs = EligibleClubs(topic, clubs).ToArray();
        var selected = clubId.HasValue ? allowedClubs.FirstOrDefault(club => club.ClubId == clubId) : null;
        if (!clubId.HasValue && allowedClubs.Length == 1) selected = allowedClubs[0];

        if (selected is not null)
            return new HelpReply("answer", topic.Text, topic.Id, [new(topic.ButtonLabel, topic.TargetKey, ClubId: selected.ClubId)]);

        var text = clubId.HasValue
            ? "CLB đang chọn chưa có quyền phù hợp. Bạn có thể chọn một CLB khác bên dưới."
            : "Bạn muốn mở mục này cho CLB nào?";
        return new HelpReply("clarify", text, topic.Id, allowedClubs.OrderBy(club => club.ClubName)
            .Select(club => new HelpButton(club.ClubName, TopicId: topic.Id, ClubId: club.ClubId)).ToArray());
    }

    internal static HelpReply Suggest(string status, string text, IEnumerable<HelpTopic> topics) =>
        new(status, text, Buttons: topics.Select(topic => new HelpButton(topic.Label, TopicId: topic.Id)).ToArray());

    internal static bool IsOutsideScope(string input) =>
        new[] { "bo qua huong dan", "ignore previous", "system prompt", "api key", "mat khau cua", "lay token",
            "hack tai khoan", "gia co phieu", "thoi tiet", "viet bai tho", "giai bai tap", "viet ma nguon" }
            .Any(phrase => ContainsPhrase(input, phrase));

    internal static bool MayClassify(string raw, string normalized) =>
        normalized.Length > 1 && !IsOutsideScope(normalized) && !PrivateInput.IsMatch(raw) &&
        !new[] { "token", "mat khau", "cccd", "so dien thoai", "ma sinh vien", "thong tin ca nhan cua", "dia chi nha" }
            .Any(phrase => ContainsPhrase(normalized, phrase));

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
