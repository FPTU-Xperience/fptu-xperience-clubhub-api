using ActivityService.Endpoints;
using ActivityService.Extensions;

var builder = WebApplication.CreateBuilder(args);

// Đăng ký DbContext, JWT, HttpClient, Redis,
// Swagger, CORS, HealthCheck và các service.
builder.Services.AddActivityService(builder.Configuration, builder.Environment);

var app = builder.Build();

// Cấu hình exception handling, Swagger,
// CORS, Authentication và Authorization.
app.UseActivityServicePipeline();

// Đăng ký các nhóm endpoint.
app.MapCampusRewardProofEndpoints();
app.MapAchievementMissionSourceEndpoints();
app.MapSystemEndpoints();
app.MapActivityEndpoints();
app.MapActivityContestEndpoints();
app.MapActivityBookingEndpoints();
app.MapActivityApplicationEndpoints();
app.MapActivityStaffingEndpoints();
app.MapStudentActivityEndpoints();
app.MapStudentSessionSourceEndpoints();
app.MapStudentActivityHistoryEndpoints();
app.MapMemberStatisticsEndpoints();
app.MapAttendanceManagementEndpoints();

// Khởi tạo database, nâng cấp schema và seed dữ liệu.
await app.InitializeActivityDatabaseAsync();

app.Run();

// Hỗ trợ integration test bằng WebApplicationFactory<Program>.
public partial class Program;
