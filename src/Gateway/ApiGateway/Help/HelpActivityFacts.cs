using System.Net.Http.Headers;
using System.Net.Http.Json;
using ClubReportHub.Shared.Auth;

namespace ApiGateway.Help;

public sealed record HelpScreenState(int? ActivityId = null, string? Tab = null);

internal sealed class HelpActivityFacts(HttpClient http, IConfiguration configuration)
{
    internal async Task<ActivityState?> ReadAsync(int id, int clubId, string bearerToken, CancellationToken cancellationToken)
    {
        var activity = await GetAsync<ActivityState>($"/api/activities/{id}", bearerToken, cancellationToken);
        return activity?.Id == id && activity.ClubId == clubId ? activity : null;
    }

    internal async Task<ClosingState?> ReadClosingAsync(int id, int clubId, string bearerToken, CancellationToken cancellationToken)
    {
        var activity = await ReadAsync(id, clubId, bearerToken, cancellationToken);
        return activity is null ? null
            : await GetAsync<ClosingState>($"/api/activities/{id}/closing-report", bearerToken, cancellationToken);
    }

    private async Task<T?> GetAsync<T>(string path, string bearerToken, CancellationToken cancellationToken) where T : class
    {
        var service = configuration["ReverseProxy:Clusters:activity-service:Destinations:primary:Address"];
        if (string.IsNullOrWhiteSpace(bearerToken) || !Uri.TryCreate(service, UriKind.Absolute, out var origin) ||
            origin.Scheme is not ("http" or "https")) return null;

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken);
        }
        catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException ||
            (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    internal static HelpReply ExplainClosing(HelpReply reply, ClosingState closing)
    {
        var reviewStatus = closing.Report?.Status is "DRAFT" or "SUBMITTED" or "RETURNED" or "APPROVED" or "REJECTED"
            ? closing.Report.Status : null;
        reply = reply with
        {
            Evidence = new(closing.Available ? "closingReport" : "closingReportNotOpen",
            CanPerformAction: closing.Available && closing.CanSubmit, ReviewStatus: reviewStatus, IsOverdue: closing.IsOverdue)
        };
        if (!closing.Available)
            return reply with
            {
                Status = "blocked",
                Text = "Hoạt động này chưa hoàn thành nên form nộp báo cáo kết thúc chưa mở.",
                Steps = ["Kiểm tra trạng thái hoạt động trong chi tiết, rồi quay lại mục Báo cáo kết thúc sau khi hoàn thành."]
            };

        if (!closing.CanSubmit)
        {
            var reason = closing.Report?.Status switch
            {
                "APPROVED" => "CTSV đã duyệt báo cáo kết thúc của hoạt động này.",
                "SUBMITTED" when closing.IsOverdue => "Báo cáo đã được nộp quá hạn và không đủ điều kiện duyệt.",
                "SUBMITTED" => "Báo cáo đã gửi và đang chờ CTSV duyệt. Nếu CTSV trả sửa, form sẽ mở lại cho người có quyền nộp.",
                _ => "Hệ thống hiện không cho phép tài khoản này nộp báo cáo kết thúc của hoạt động."
            };
            return reply with { Status = "blocked", Text = reason, Steps = ["Mở mục Báo cáo kết thúc để kiểm tra trạng thái và ghi chú của CTSV, nếu có."] };
        }

        var action = closing.Report?.Status == "RETURNED" ? "Gửi lại báo cáo" : "Nộp báo cáo";
        return reply with
        {
            Text = closing.IsOverdue ? "Bạn vẫn có thể nộp. Báo cáo quá hạn được lưu và không đủ điều kiện duyệt."
                : $"Form đang mở. Bạn có thể bấm {action} trong mục Báo cáo kết thúc.",
            Steps = [$"Trong mục Báo cáo kết thúc, điền Tổng kết và phần Đề xuất cải thiện nếu có, rồi bấm {action}."]
        };
    }

    internal static HelpReply Explain(HelpTopic topic, HelpContext context, IReadOnlyList<ClubAccessSnapshot> clubs, ActivityState? activity)
    {
        var visible = clubs.Where(HelpCatalog.CanViewClub).ToArray();
        var selected = context.ClubId.HasValue ? visible.FirstOrDefault(item => item.ClubId == context.ClubId)
            : visible.Length == 1 ? visible[0] : null;
        if (selected is null)
            return new HelpReply("clarify", context.ClubId.HasValue
                ? "Mình chưa xác nhận được quyền vào CLB đang mở. Bạn muốn hỏi CLB nào?"
                : "Bạn muốn sửa hoạt động của CLB nào?", topic.Id,
                visible.Select(club => new HelpButton(club.ClubName, TopicId: topic.Id, ClubId: club.ClubId)).ToArray(), context);

        context = context with { ClubId = selected.ClubId };
        var open = new HelpButton("Mở Hoạt động của CLB", "club-activities", topic.Id, selected.ClubId, context.SemesterId);
        var missingDetail = activity is null ? " Bạn đang muốn đổi lịch, địa điểm hay nội dung của hoạt động nào?" : "";
        if (!selected.HasCapability("event.content.write"))
            return new HelpReply("blocked", $"Ở {selected.ClubName}, bạn có thể xem hoạt động. Tài khoản hiện chưa có quyền chỉnh nội dung hoạt động của CLB này.{missingDetail}",
                topic.Id, [open], context, ["Nếu cần thay đổi, nhờ người có quyền quản lý hoạt động kiểm tra và cập nhật trong workspace của CLB."])
            { Evidence = new("clubPermissionDenied", CanPerformAction: false, CanView: true) };

        if (activity?.SourceApplicationId is not null)
        {
            var next = selected.CanManage
                ? "Nếu cần đổi lịch, mở chi tiết và dùng mục đổi lịch khi giao diện cho phép."
                : "Nếu cần đổi lịch, nhờ người quản lý CLB kiểm tra thao tác đổi lịch.";
            return new HelpReply("blocked", "Hoạt động này được tạo từ hồ sơ đề xuất. Nút Chỉnh sửa chung bị khóa đối với các thông tin chính.",
                topic.Id, [open], context, [next, "Nội dung hiển thị hoặc ảnh bìa có quyền và thao tác riêng."])
            { Evidence = new("linkedActivityGeneralEditBlocked", CanPerformAction: false, CanView: true) };
        }

        return new HelpReply("answer", $"Bạn đang hỏi về hoạt động của {selected.ClubName}.{missingDetail}", topic.Id,
            [open], context, ["Mở Hoạt động của CLB và chọn hoạt động cần sửa.",
                "Với hoạt động độc lập, kiểm tra nút Chỉnh sửa trong chi tiết. Trạng thái hoạt động và lịch sử phiên hoặc điểm danh có thể giới hạn việc cập nhật.",
                "Nếu hoạt động liên kết hồ sơ đề xuất, kiểm tra thao tác riêng cho phần bạn muốn đổi."])
        { Evidence = new(activity is null ? "activityEditStateUnverified" : "standaloneActivity", CanView: true) };
    }

    internal sealed record ActivityState(int Id, int ClubId, int? SourceApplicationId);
    internal sealed record ClosingState(bool Available, bool CanSubmit, bool IsOverdue, ClosingReport? Report);
    internal sealed record ClosingReport(string Status);
}
