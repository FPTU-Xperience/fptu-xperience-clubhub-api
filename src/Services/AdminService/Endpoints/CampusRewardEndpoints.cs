using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AdminService.Data;
using AdminService.Security;
using AdminService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;
namespace AdminService.Endpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CampusRewardInput(string Label, string Description, string Kind, string CampusCode, string SemesterId,
    string Condition, int? ActivityId = null, Guid? QuestId = null, int? FromRank = null, int? ToRank = null, int? Stock = null,
    Dictionary<string, string>? Palette = null, string? AssetUrl = null, IReadOnlyList<Guid>? GrantIds = null, Guid? ExpectedVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActivityTag = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CampusRewardStateInput(Guid ExpectedVersion, string Status);
public static class CampusRewardEndpoints
{
    public static void MapCampusRewardEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/campus-rewards").AddEndpointFilter<CampusRewardAuthorityFilter>().RequireAuthorization(AdminPolicies.AnyActor);
        group.MapGet("", Catalog);
        group.MapPost("", Create).RequireAuthorization(AdminPolicies.BackofficeUser);
        group.MapPatch("/{id:guid}", Update).RequireAuthorization(AdminPolicies.BackofficeUser);
        group.MapPost("/{id:guid}/status", Status).RequireAuthorization(AdminPolicies.BackofficeUser);
        group.MapGet("/{id:guid}/grants", History).RequireAuthorization(AdminPolicies.BackofficeUser);
    }
    private static bool Manager(HttpContext http) => http.User.IsInRole(AuthRoles.Admin) || http.User.IsInRole(AuthRoles.StudentAffairsAdmin);
    private static bool Scope(HttpContext http, string campus) => http.User.IsInRole(AuthRoles.Admin) || http.Items["CampusRewardCampus"] as string == campus;
    private static async Task<InternalUserProfile?> Profile(HttpContext http, CancellationToken ct)
    {
        var profile = (await http.RequestServices.GetRequiredService<CurrentUserProfileClient>().GetAsync([http.User.GetUserId()], ct)).GetValueOrDefault(http.User.GetUserId());
        if (profile is not { IsActive: true, IsLocked: false }) return null;
        http.Items["CampusRewardCampus"] = profile.CampusCode;
        return profile;
    }
    private static object Body(CampusReward rule, ClubReward reward, ClubCosmeticDefinition[] definitions, int granted, bool owned) => new
    {
        reward.Id,
        reward.Label,
        reward.Description,
        reward.Kind,
        reward.Status,
        reward.Version,
        rule.CampusCode,
        rule.SemesterId,
        rule.Condition,
        rule.ActivityId,
        rule.ActivityTag,
        rule.QuestId,
        rule.FromRank,
        rule.ToRank,
        stock = rule.GetStockLimit(),
        granted,
        remaining = rule.GetStockLimit() is int stock ? stock - granted : (int?)null,
        owned,
        autoAward = true,
        canClaim = false,
        grants = definitions.Where(x => (JsonSerializer.Deserialize<Guid[]>(reward.GrantIdsJson) ?? []).Contains(x.Id))
            .Select(x => new { cosmeticId = x.Id, issuerClubId = 0, issuerScope = "CAMPUS", x.Kind, x.Label, definition = JsonSerializer.Deserialize<JsonElement>(x.DefinitionJson) })
    };
    private static async Task<IResult> Catalog(bool? manage, string? semester, string? campusCode, string? search, int? page, int? pageSize,
        AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var profile = await Profile(http, ct); if (profile is null) return Results.Forbid();
        if (manage == true && !Manager(http)) return Results.Forbid();
        if (page is < 1 || pageSize is < 1 or > 100 || search?.Length > 200) return Results.BadRequest();
        var query = from rule in db.Set<CampusReward>().AsNoTracking() join reward in db.Set<ClubReward>().AsNoTracking() on rule.Id equals reward.Id select new { rule, reward };
        if (manage == true)
        {
            if (!http.User.IsInRole(AuthRoles.Admin)) query = query.Where(x => x.rule.CampusCode == profile.CampusCode);
        }
        else query = query.Where(x => x.reward.Status == "PUBLISHED" && (x.rule.CampusCode == profile.CampusCode || x.rule.CampusCode == "GLOBAL"));
        if (Guid.TryParse(semester, out var semesterId))
            semester = await db.Semesters.Where(x => x.Id == semesterId).Select(x => x.SemesterCode).SingleOrDefaultAsync(ct) ?? semester;
        if (!string.IsNullOrWhiteSpace(semester)) query = query.Where(x => x.rule.SemesterId == semester);
        if (!string.IsNullOrWhiteSpace(campusCode) && campusCode != "GLOBAL") query = query.Where(x => x.rule.CampusCode == campusCode || x.rule.CampusCode == "GLOBAL");
        if (!string.IsNullOrWhiteSpace(search)) query = query.Where(x => x.reward.Label.Contains(search) || x.reward.Description.Contains(search));
        var p = page ?? 1; var size = pageSize ?? 24; var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.reward.CreatedAt).ThenBy(x => x.reward.Id).Skip((int)Math.Min((long)(p - 1) * size, int.MaxValue)).Take(size).ToArrayAsync(ct);
        var ids = rows.Select(x => x.reward.Id).ToArray();
        var counts = await db.Set<CampusRewardGrant>().Where(x => ids.Contains(x.RewardId)).GroupBy(x => x.RewardId).Select(x => new { Id = x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Id, x => x.Count, ct);
        var owned = await db.Set<CampusRewardGrant>().Where(x => ids.Contains(x.RewardId) && x.UserId == profile.Id).Select(x => x.RewardId).ToArrayAsync(ct);
        var cosmeticIds = rows.SelectMany(x => JsonSerializer.Deserialize<Guid[]>(x.reward.GrantIdsJson) ?? []).Distinct().ToArray();
        var definitions = await db.Set<ClubCosmeticDefinition>().AsNoTracking().Where(x => x.ClubId == 0 && cosmeticIds.Contains(x.Id)).ToArrayAsync(ct);
        return Results.Ok(new { items = rows.Select(x => Body(x.rule, x.reward, definitions, counts.GetValueOrDefault(x.rule.Id), owned.Contains(x.rule.Id))), page = p, pageSize = size, totalItems = total, totalPages = (int)Math.Ceiling((double)total / size) });
    }
    private static Task<IResult> Create(AdminDbContext db, HttpContext http, CancellationToken ct) => Save(null, db, http, ct);
    private static Task<IResult> Update(Guid id, AdminDbContext db, HttpContext http, CancellationToken ct) => Save(id, db, http, ct);
    private static async Task<IResult> Save(Guid? id, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        if (await Profile(http, ct) is null) return Results.Forbid();
        var input = await BoundedJsonRequest.ReadAsync<CampusRewardInput>(http, 16384, ct);
        if (!Scope(http, input.CampusCode)) return Results.Forbid();
        if (id is not null)
        {
            var existing = await db.Set<CampusReward>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (existing is null) return Results.NotFound();
            if (!Scope(http, existing.CampusCode)) return Results.Forbid();
        }
        return await ApiOperations.ExecuteAsync(http, db, input, () => SaveDraft(id, input, db, http, ct), ct);
    }
    private static async Task<IResult> SaveDraft(Guid? id, CampusRewardInput input, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        var tagged = input.Condition == CampusRewardTag.Condition;
        var activityTag = tagged ? CampusRewardTag.Normalize(input.ActivityTag) : null;
        if (string.IsNullOrWhiteSpace(input.Label) || input.Label.Length > 80 || input.Description is null || input.Description.Length > 2000
            || !CampusCodes.All.Contains(input.CampusCode) || string.IsNullOrWhiteSpace(input.SemesterId) || input.SemesterId.Length > 30 || input.Stock is < 1 or > 100000
            || input.Kind is not ("COLOR" or "SHAPE" or "FRAME" or "BUNDLE")
            || input.Condition is not ("ACTIVITY_ATTENDANCE" or "QUEST_COMPLETED" or "CONTEST_RANK" or CampusRewardTag.Condition)
            || input.Condition == "QUEST_COMPLETED" && (input.QuestId is null || input.QuestId == Guid.Empty || input.ActivityId is not null)
            || input.Condition is "ACTIVITY_ATTENDANCE" or "CONTEST_RANK" && (input.ActivityId is null or <= 0 || input.QuestId is not null)
            || tagged && (activityTag is null || input.ActivityId is not null || input.QuestId is not null || input.CampusCode == "GLOBAL")
            || !tagged && input.ActivityTag is not null
            || input.Condition == "CONTEST_RANK" && (input.FromRank is null or < 1 || input.ToRank is null or > 100000 || input.ToRank < input.FromRank)
            || input.Condition != "CONTEST_RANK" && (input.FromRank is not null || input.ToRank is not null))
            return ApiOperations.Error(400, "INVALID_CAMPUS_REWARD", "Check reward, semester and condition fields.");
        if (!await db.Semesters.AnyAsync(x => x.SemesterCode == input.SemesterId, ct)) return ApiOperations.Error(400, "SEMESTER_NOT_FOUND", "Select an existing semester.");
        var reward = id is null ? new ClubReward { ClubId = 0, CreatedBy = http.User.GetUserId(), CreatedAt = DateTimeOffset.UtcNow } : await db.Set<ClubReward>().SingleOrDefaultAsync(x => x.Id == id && x.ClubId == 0, ct);
        var rule = id is null ? new CampusReward { Id = reward!.Id } : await db.Set<CampusReward>().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (reward is null || rule is null) return Results.NotFound();
        if (id is not null && !Scope(http, rule.CampusCode)) return Results.Forbid();
        if (reward.Status != "DRAFT" || id is not null && reward.Version != input.ExpectedVersion) return ApiOperations.Error(409, "REWARD_LOCKED", "Only the current draft can be edited.");
        rule.CampusCode = input.CampusCode; rule.SemesterId = input.SemesterId; rule.Condition = input.Condition; rule.ActivityId = input.ActivityId;
        rule.QuestId = input.QuestId; rule.FromRank = input.FromRank; rule.ToRank = input.ToRank;
        rule.Stock = input.Condition == CampusReward.QuestCompleted ? null : input.Stock;
        rule.ActivityTag = activityTag;
        var error = await http.RequestServices.GetRequiredService<CampusRewardService>().ValidateRuleAsync(rule, ct);
        if (error is not null) return ApiOperations.Error(400, error, "The condition must reference a school activity or quest in this campus and semester.");
        Guid[] grants;
        if (input.Kind == "BUNDLE")
        {
            grants = input.GrantIds?.Distinct().ToArray() ?? [];
            var defs = await db.Set<ClubCosmeticDefinition>().AsNoTracking().Where(x => grants.Contains(x.Id) && x.ClubId == 0).ToArrayAsync(ct);
            // A bundle can reference only definitions issued by this campus's own reward records.
            var permitted = await (from r in db.Set<ClubReward>() join c in db.Set<CampusReward>() on r.Id equals c.Id where c.CampusCode == input.CampusCode select r.GrantIdsJson).ToArrayAsync(ct);
            var allowed = permitted.SelectMany(x => JsonSerializer.Deserialize<Guid[]>(x) ?? []).ToHashSet();
            if (grants.Length != 2 || grants.Any(x => !allowed.Contains(x)) || defs.Count(x => x.Kind == "COLOR") != 1 || defs.Count(x => x.Kind == "SHAPE") != 1 || input.AssetUrl is not null || input.Palette is not null)
                return ApiOperations.Error(400, "INVALID_BUNDLE", "Select one school color and one school shape from this campus.");
        }
        else
        {
            object definition;
            if (input.Kind == "COLOR")
            {
                var keys = new[] { "background", "secondary", "accent", "ink" };
                if (input.AssetUrl is not null || input.Palette is null || input.Palette.Count != 4 || keys.Any(k => !input.Palette.TryGetValue(k, out var value) || !Regex.IsMatch(value ?? "", "^#[0-9a-fA-F]{6}$")))
                    return ApiOperations.Error(400, "INVALID_PALETTE", "Provide four solid HEX colors.");
                definition = input.Palette;
            }
            else
            {
                if (input.Palette is not null || string.IsNullOrWhiteSpace(input.AssetUrl)) return ApiOperations.Error(400, "REWARD_ASSET_REQUIRED", "Upload a school reward image.");
                var currentIds = JsonSerializer.Deserialize<Guid[]>(reward.GrantIdsJson) ?? [];
                var currentDefinition = await db.Set<ClubCosmeticDefinition>().AsNoTracking().SingleOrDefaultAsync(x => currentIds.Contains(x.Id) && x.Kind == input.Kind && x.ClubId == 0, ct);
                var currentAsset = currentDefinition is null ? null : JsonSerializer.Deserialize<JsonElement>(currentDefinition.DefinitionJson).GetProperty("assetUrl").GetString();
                var asset = await http.RequestServices.GetRequiredService<MediaAttachmentClient>().VerifyAsync(input.AssetUrl, currentAsset, "campus-reward", http.User.GetUserId(), http, ct);
                if (asset.StatusCode != 200) return ApiOperations.Error(asset.StatusCode, asset.Code ?? "INVALID_ASSET", "The school reward image could not be verified.");
                definition = new { assetUrl = asset.PublicUrl };
            }
            if (input.GrantIds is not null) return Results.BadRequest();
            var cosmetic = new ClubCosmeticDefinition { ClubId = 0, Kind = input.Kind, Label = input.Label.Trim(), DefinitionJson = JsonSerializer.Serialize(definition), CreatedAt = DateTimeOffset.UtcNow };
            db.Add(cosmetic); grants = [cosmetic.Id];
        }
        reward.Label = input.Label.Trim(); reward.Description = input.Description.Trim(); reward.Kind = input.Kind; reward.Price = 0;
        reward.GrantIdsJson = JsonSerializer.Serialize(grants); reward.Version = Guid.NewGuid();
        if (id is null) db.AddRange(reward, rule);
        Audit(db, reward, rule, http, id is null ? "CAMPUS_CREATE" : "CAMPUS_UPDATE");
        await db.SaveChangesAsync(ct); return Results.Ok(new { reward.Id, reward.Version });
    }
    private static async Task<IResult> Status(Guid id, CampusRewardStateInput input, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        if (await Profile(http, ct) is null) return Results.Forbid();
        var rule = await db.Set<CampusReward>().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (rule is null) return Results.NotFound(); if (!Scope(http, rule.CampusCode)) return Results.Forbid();
        var reward = await db.Set<ClubReward>().SingleAsync(x => x.Id == id, ct);
        if (reward.Version != input.ExpectedVersion || !(reward.Status == "DRAFT" && input.Status == "PUBLISHED" || reward.Status is "DRAFT" or "PUBLISHED" && input.Status == "RETIRED"))
            return ApiOperations.Error(409, "REWARD_STATE_CONFLICT", "Refresh the reward and use a supported state transition.");
        if (input.Status == "PUBLISHED") { var error = await http.RequestServices.GetRequiredService<CampusRewardService>().ValidateRuleAsync(rule, ct); if (error is not null) return ApiOperations.Error(409, error, "The condition is unavailable."); }
        reward.Status = input.Status; reward.Version = Guid.NewGuid(); Audit(db, reward, rule, http, "CAMPUS_" + input.Status);
        await db.SaveChangesAsync(ct); return Results.Ok(new { reward.Id, reward.Version, reward.Status });
    }
    private static void Audit(AdminDbContext db, ClubReward reward, CampusReward rule, HttpContext http, string action) => db.Add(new ClubRewardAudit
    {
        RewardId = reward.Id,
        ActorId = http.User.GetUserId(),
        Action = action,
        SnapshotJson = JsonSerializer.Serialize(new { reward, rule }),
        CreatedAt = DateTimeOffset.UtcNow
    });
    private static async Task<IResult> History(Guid id, int? page, int? pageSize, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store"; if (await Profile(http, ct) is null) return Results.Forbid();
        var rule = await db.Set<CampusReward>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (rule is null) return Results.NotFound(); if (!Scope(http, rule.CampusCode)) return Results.Forbid();
        if (page is < 1 || pageSize is < 1 or > 100) return Results.BadRequest(); var p = page ?? 1; var size = pageSize ?? 20;
        var query = db.Set<CampusRewardGrant>().AsNoTracking().Where(x => x.RewardId == id); var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.AwardedAt).ThenBy(x => x.Id).Skip((int)Math.Min((long)(p - 1) * size, int.MaxValue)).Take(size).ToArrayAsync(ct);
        var people = await http.RequestServices.GetRequiredService<CurrentUserProfileClient>().GetAsync(rows.Select(x => x.UserId), ct);
        return Results.Ok(new { items = rows.Select(x => new { x.Id, x.UserId, studentName = people.GetValueOrDefault(x.UserId)?.FullName, x.ReceiptId, x.AwardedAt, proof = JsonSerializer.Deserialize<JsonElement>(x.ProofJson) }), page = p, pageSize = size, totalItems = total, totalPages = (int)Math.Ceiling((double)total / size) });
    }
}

internal sealed class CampusRewardAuthorityFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !context.HttpContext.RequestAborted.IsCancellationRequested)
        { return ApiOperations.Error(503, "CAMPUS_REWARD_AUTHORITY_UNAVAILABLE", "Nguồn xác minh phần thưởng chưa khả dụng. Vui lòng thử lại."); }
    }
}
