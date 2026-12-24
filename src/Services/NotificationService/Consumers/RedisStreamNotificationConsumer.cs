using System.Diagnostics;
using System.Text.Json;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NotificationService.Data;
using NotificationService.Endpoints;
using NotificationService.Models;
using StackExchange.Redis;

namespace NotificationService.Consumers;

/// <summary>
/// Consumes events from Redis Streams using XREADGROUP.
/// Creates Notifications in the database and acknowledges messages after successful processing.
/// </summary>
public sealed class RedisStreamNotificationConsumer : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IDatabase _db;
    private readonly IConnectionMultiplexer _redis;
    private readonly RedisStreamOptions _options;
    private readonly string _consumerName;
    private readonly ILogger<RedisStreamNotificationConsumer> _logger;

    public RedisStreamNotificationConsumer(
        IServiceScopeFactory scopeFactory,
        IConnectionMultiplexer connectionMultiplexer,
        IOptions<RedisStreamOptions> options,
        ILogger<RedisStreamNotificationConsumer> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _redis = connectionMultiplexer;
        _db = connectionMultiplexer.GetDatabase();
        _consumerName = $"{_options.ConsumerNamePrefix}-{Environment.MachineName}-{Environment.ProcessId}";
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retryDelay = TimeSpan.FromSeconds(5);
        // Keep retrying until Redis becomes available. A temporary startup outage
        // must not disable notifications for the lifetime of the service.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await EnsureConsumerGroupAsync(stoppingToken);
                _logger.LogInformation(
                    "Redis Stream consumer started. Stream: '{StreamName}', Group: '{ConsumerGroup}', Consumer: '{ConsumerName}'",
                    _options.StreamName,
                    _options.ConsumerGroup,
                    _consumerName);
                break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Redis consumer failed to initialize. Retrying in {Delay}s...",
                    retryDelay.TotalSeconds);
                await Task.Delay(retryDelay, stoppingToken);
                retryDelay = TimeSpan.FromSeconds(Math.Min(30, retryDelay.TotalSeconds * 1.5));
            }
        }

        // Phase 1.5: Startup Catch-up and Recovery
        // Process any existing unconsumed or abandoned pending messages before switching to new messages
        try
        {
            await CatchUpExistingMessagesAsync(stoppingToken);
            await RecoverPendingMessagesAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during startup catch-up/recovery. Continuing to main loop.");
        }

        // Phase 2: Main consumption loop — read new messages and periodically recover pending
        var lastPendingCheck = DateTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReadNewMessagesAsync(stoppingToken);

                if (DateTime.UtcNow - lastPendingCheck >= TimeSpan.FromMilliseconds(_options.PendingRecoveryIntervalMs))
                {
                    lastPendingCheck = DateTime.UtcNow;
                    await RecoverPendingMessagesAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in Redis consumer loop. Will retry after poll interval.");
                await Task.Delay(_options.PollIntervalMs, stoppingToken);
            }
        }
    }

    private async Task EnsureConsumerGroupAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _db.StreamCreateConsumerGroupAsync(
                _options.StreamName,
                _options.ConsumerGroup,
                StreamPosition.Beginning,
                createStream: true);
            _logger.LogInformation("Created consumer group '{ConsumerGroup}' on stream '{StreamName}'",
                _options.ConsumerGroup, _options.StreamName);
        }
        catch (RedisServerException ex) when (ex.Message.Contains("BUSYGROUP", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("Consumer group '{ConsumerGroup}' already exists on stream '{StreamName}'",
                _options.ConsumerGroup, _options.StreamName);
        }
    }

    /// <summary>
    /// Reads unacknowledged messages belonging to this consumer from the stream PEL during startup.
    /// Uses iterative pagination advancing lastId to prevent recursion and infinite loops.
    /// </summary>
    internal async Task CatchUpExistingMessagesAsync(CancellationToken cancellationToken)
    {
        try
        {
            RedisValue lastId = "0-0";
            while (!cancellationToken.IsCancellationRequested)
            {
                var entries = await _db.StreamReadGroupAsync(
                    _options.StreamName,
                    _options.ConsumerGroup,
                    _consumerName,
                    lastId,
                    count: _options.BatchSize);

                if (entries.Length == 0)
                {
                    _logger.LogDebug("No unacknowledged messages in stream '{StreamName}' during catch-up", _options.StreamName);
                    break;
                }

                _logger.LogInformation(
                    "Catch-up phase: found {Count} unacknowledged message(s) in stream '{StreamName}'",
                    entries.Length, _options.StreamName);

                lastId = entries[^1].Id;

                foreach (var entry in entries)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    try
                    {
                        await ProcessMessageAsync(entry, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error processing entry {Id} during catch-up", entry.Id);
                    }
                }
            }
        }
        catch (RedisServerException ex) when (ex.Message.Contains("NOGROUP", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Consumer group disappeared during catch-up. Will retry on next loop.");
        }
        catch (RedisException)
        {
            _logger.LogDebug("Stream '{StreamName}' does not exist yet, skipping catch-up", _options.StreamName);
        }
    }

    /// <summary>
    /// Recovers abandoned or unacknowledged messages from the consumer group PEL.
    /// Inspects the group's pending entries list, identifies messages exceeding the idle threshold,
    /// claims them for this consumer instance, and re-processes them.
    /// </summary>
    internal async Task RecoverPendingMessagesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var pending = await _db.StreamPendingMessagesAsync(
                _options.StreamName,
                _options.ConsumerGroup,
                count: _options.BatchSize,
                consumerName: RedisValue.Null,
                minId: "-",
                maxId: "+");

            if (pending.Length == 0) return;

            var eligible = pending
                .Where(p => p.IdleTimeInMilliseconds >= _options.PendingMessageIdleThresholdMs)
                .ToArray();

            if (eligible.Length == 0) return;

            var eligibleIds = eligible
                .Select(p => p.MessageId)
                .ToArray();

            var claimedEntries = await _db.StreamClaimAsync(
                _options.StreamName,
                _options.ConsumerGroup,
                _consumerName,
                minIdleTimeInMs: _options.PendingMessageIdleThresholdMs,
                messageIds: eligibleIds);

            if (claimedEntries.Length > 0)
            {
                _logger.LogInformation(
                    "Claimed {Count} stale pending message(s) from stream '{StreamName}' for consumer '{ConsumerName}'",
                    claimedEntries.Length, _options.StreamName, _consumerName);

                foreach (var entry in claimedEntries)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    await ProcessMessageAsync(entry, cancellationToken);
                }
            }
        }
        catch (RedisException ex)
        {
            _logger.LogWarning(ex, "Redis error during pending message recovery on stream '{StreamName}'. Will retry on next cycle.", _options.StreamName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during pending message recovery on stream '{StreamName}'", _options.StreamName);
        }
    }

    private async Task ReadNewMessagesAsync(CancellationToken stoppingToken)
    {
        // '>' means: only messages delivered to this consumer group AFTER the last acknowledged message
        var entries = await _db.StreamReadGroupAsync(
            _options.StreamName,
            _options.ConsumerGroup,
            _consumerName,
            StreamPosition.NewMessages,
            count: _options.BatchSize);

        if (entries.Length == 0)
        {
            await Task.Delay(_options.PollIntervalMs, stoppingToken);
            return;
        }

        var batchStopwatch = Stopwatch.StartNew();
        foreach (var entry in entries)
        {
            if (stoppingToken.IsCancellationRequested) break;
            await ProcessMessageAsync(entry, stoppingToken);
        }
        batchStopwatch.Stop();

        _logger.LogDebug(
            "Processed batch of {Count} messages in {ElapsedMs}ms by consumer '{ConsumerName}'",
            entries.Length, batchStopwatch.ElapsedMilliseconds, _consumerName);
    }

    internal async Task ProcessMessageAsync(StreamEntry entry, CancellationToken cancellationToken)
    {
        var redisEntryId = entry.Id;
        Guid eventId;
        string routingKey;
        string payload;
        string correlationId;

        try
        {
            var fields = entry.Values.ToDictionary(
                x => x.Name.ToString(),
                x => x.Value.ToString(),
                StringComparer.OrdinalIgnoreCase);

            if (!fields.TryGetValue("eventId", out var eventIdStr) || !Guid.TryParse(eventIdStr, out eventId))
            {
                _logger.LogWarning("Stream entry {RedisEntryId} has no valid eventId, acknowledging and skipping.", redisEntryId);
                await AcknowledgeMessageAsync(redisEntryId);
                return;
            }

            routingKey = fields.GetValueOrDefault("eventType", "");
            payload = fields.GetValueOrDefault("payload", "{}");
            correlationId = fields.GetValueOrDefault("correlationId", Guid.NewGuid().ToString("N"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read fields from stream entry {RedisEntryId}", redisEntryId);
            return; // Do not ACK — message stays pending
        }

        using (_logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId }))
        {
            var msgStopwatch = Stopwatch.StartNew();
            try
            {
                using var scope = _scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();

                // Idempotency: skip if already processed
                var alreadyProcessed = await db.ProcessedEvents
                    .AnyAsync(x => x.EventId == eventId, cancellationToken);
                if (alreadyProcessed)
                {
                    _logger.LogDebug("Skipping duplicate event {EventId} (already processed)", eventId);
                    await AcknowledgeMessageAsync(redisEntryId);
                    return;
                }

                using var document = JsonDocument.Parse(payload);
                var root = document.RootElement;
                var notifications = CreateNotifications(routingKey, root);
                var targetPath = NotificationTargetPath(routingKey, root);
                foreach (var notification in notifications) notification.TargetPath = targetPath;

                db.Notifications.AddRange(notifications);
                db.ProcessedEvents.Add(new ProcessedEvent
                {
                    EventId = eventId,
                    RoutingKey = routingKey,
                    ProcessedAtUtc = DateTimeOffset.UtcNow
                });

                await db.SaveChangesAsync(cancellationToken);
                await NotificationUpdates.PublishAsync(_redis.GetSubscriber(), notifications
                    .Where(notification => notification.RecipientUserId.HasValue || (notification.RecipientRole is not null &&
                        (notification.RecipientRole != AuthRoles.StudentAffairsAdmin || notification.EventType != EventRoutingKeys.ReportSubmitted ||
                            notification.RecipientCampus is not null)))
                    .Select(notification => notification.RecipientUserId is int id
                        ? NotificationUpdates.UserChannel(id)
                        : NotificationUpdates.RoleChannel(notification.RecipientRole!, notification.RecipientCampus)), _logger);
                await AcknowledgeMessageAsync(redisEntryId);

                msgStopwatch.Stop();
                _logger.LogInformation(
                    "Processed event {EventId} ({EventType}) -> {NotificationCount} notification(s) created. RedisEntryId: {RedisEntryId}. Duration: {DurationMs}ms",
                    eventId, routingKey, notifications.Count, redisEntryId, msgStopwatch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                msgStopwatch.Stop();

                // Inspect delivery attempts from pending messages info
                try
                {
                    var pending = await _db.StreamPendingMessagesAsync(
                        _options.StreamName,
                        _options.ConsumerGroup,
                        1,
                        RedisValue.Null,
                        redisEntryId,
                        redisEntryId);

                    var deliveryCount = pending.Length > 0 ? pending[0].DeliveryCount : 1;

                    if (deliveryCount >= _options.MaxDeliveryAttempts)
                    {
                        await MoveToDeadLetterQueueAsync(entry, eventId, routingKey, ex.Message, (int)deliveryCount, cancellationToken);
                    }
                    else
                    {
                        _logger.LogError(ex,
                            "Failed to process event {EventId} ({EventType}) from RedisEntryId {RedisEntryId}. Attempt {Attempt}/{Max}. Message remains pending.",
                            eventId, routingKey, redisEntryId, deliveryCount, _options.MaxDeliveryAttempts);
                    }
                }
                catch (Exception pendingEx)
                {
                    _logger.LogError(pendingEx,
                        "Failed to check pending status for event {EventId}. Message remains pending. Original error: {Error}",
                        eventId, ex.Message);
                }
            }
        }
    }

    internal async Task MoveToDeadLetterQueueAsync(
        StreamEntry entry,
        Guid eventId,
        string routingKey,
        string errorMessage,
        int deliveryCount,
        CancellationToken cancellationToken)
    {
        try
        {
            var dlqValues = entry.Values.ToList();
            dlqValues.Add(new("errorReason", errorMessage));
            dlqValues.Add(new("failedAtUtc", DateTimeOffset.UtcNow.ToString("O")));
            dlqValues.Add(new("deliveryCount", deliveryCount.ToString()));
            dlqValues.Add(new("originalStream", _options.StreamName));
            dlqValues.Add(new("failedConsumer", _consumerName));

            var maxDlqLength = _options.MaxDeadLetterStreamLength > 0 ? _options.MaxDeadLetterStreamLength : (int?)null;
            await _db.StreamAddAsync(
                _options.DeadLetterStreamName,
                dlqValues.ToArray(),
                maxLength: maxDlqLength,
                useApproximateMaxLength: _options.UseApproximateTrimming,
                flags: CommandFlags.None);

            // Record in ProcessedEvents to prevent re-execution
            using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
            if (!await db.ProcessedEvents.AnyAsync(x => x.EventId == eventId, cancellationToken))
            {
                db.ProcessedEvents.Add(new ProcessedEvent
                {
                    EventId = eventId,
                    RoutingKey = $"{routingKey}:DLQ",
                    ProcessedAtUtc = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync(cancellationToken);
            }

            await AcknowledgeMessageAsync(entry.Id);
            _logger.LogWarning(
                "Event {EventId} ({EventType}) from {RedisEntryId} exceeded max delivery attempts ({Attempts}/{Max}). Moved to DLQ '{DlqStream}' and acknowledged on main stream.",
                eventId, routingKey, entry.Id, deliveryCount, _options.MaxDeliveryAttempts, _options.DeadLetterStreamName);
        }
        catch (Exception dlqEx)
        {
            _logger.LogError(dlqEx, "Failed to move event {EventId} to DLQ '{DlqStream}'", eventId, _options.DeadLetterStreamName);
        }
    }

    internal async Task AcknowledgeMessageAsync(RedisValue entryId)
    {
        await _db.StreamAcknowledgeAsync(_options.StreamName, _options.ConsumerGroup, entryId);
    }

    internal static IReadOnlyList<Notification> CreateNotifications(string routingKey, JsonElement root)
    {
        if (routingKey == InboxDeadlineReminderEvent.RoutingKey)
        {
            var kind = GetString(root, "kind");
            var title = GetString(root, "title");
            var message = GetString(root, "message");
            if (kind == InboxDeadlineReminderEvent.ReportingPeriodDue &&
                GetString(root, "recipientRole") == AuthRoles.StudentAffairsAdmin)
                return [new Notification { RecipientRole = AuthRoles.StudentAffairsAdmin, EventType = kind, Title = title, Message = message }];
            if (kind is not (InboxDeadlineReminderEvent.ActivityStarting or InboxDeadlineReminderEvent.ReportDue)) return [];

            return GetIntArray(root, "recipientUserIds").Where(id => id > 0).Distinct().Select(id => new Notification
            {
                RecipientUserId = id, EventType = kind, Title = title, Message = message
            }).ToArray();
        }
        if (routingKey == ClubReportHub.Shared.Events.ExperienceRoutingKeys.Notification)
            return GetIntArray(root, "recipientUserIds").Distinct().Where(x => x > 0).Select(userId => new Notification
            {
                RecipientUserId = userId,
                EventType = GetString(root, "kind"),
                Title = GetString(root, "title"),
                Message = GetString(root, "title")
            }).ToArray();
        if (routingKey == EventRoutingKeys.ActivityCreated)
        {
            var recipients = GetIntArray(root, "recipientUserIds");
            if (recipients.Count > 0)
            {
                return recipients.Select(userId => new Notification
                {
                    RecipientUserId = userId,
                    EventType = routingKey,
                    Title = "Hoạt động mới",
                    Message = $"{GetString(root, "clubName")} đã lên lịch hoạt động {GetString(root, "title")}."
                }).ToArray();
            }

            return [new Notification
            {
                RecipientRole = AuthRoles.ClubMember,
                EventType = routingKey,
                Title = "Hoạt động mới",
                Message = $"{GetString(root, "clubName")} đã lên lịch hoạt động {GetString(root, "title")}."
            }];
        }

        if (routingKey == EventRoutingKeys.ReportCreated)
        {
            return GetIntArray(root, "recipientUserIds")
                .Select(userId => new Notification
                {
                    RecipientUserId = userId,
                    EventType = routingKey,
                    Title = "Bản nháp báo cáo mới",
                    Message = $"Một báo cáo mới của {GetString(root, "clubName")} đã được tạo cho kỳ {GetString(root, "period")}."
                })
                .ToArray();
        }

        if (routingKey == EventRoutingKeys.ReportSubmitted)
        {
            var workflowStage = GetString(root, "workflowStage");
            var recipients = GetIntArray(root, "recipientUserIds");
            if (recipients.Count > 0)
            {
                var title = workflowStage switch
                {
                    "FinanceReview" => "Báo cáo sự kiện sắp tới cần lập ngân sách",
                    "ManagerReview" => "Hồ sơ sự kiện đang chờ chủ nhiệm xét duyệt",
                    _ => "Báo cáo đang chờ chủ nhiệm xét duyệt"
                };
                var message = workflowStage == "FinanceReview"
                    ? $"Vui lòng lập báo cáo ngân sách cho {GetString(root, "clubName")} - {GetString(root, "period")}."
                    : $"Vui lòng xét duyệt hồ sơ sự kiện và ngân sách của {GetString(root, "clubName")} - {GetString(root, "period")}.";
                return recipients.Select(userId => new Notification
                {
                    RecipientUserId = userId,
                    EventType = routingKey,
                    Title = title,
                    Message = message
                }).ToArray();
            }

            if (workflowStage == "FinalReview")
            {
                return [new Notification
                {
                    RecipientRole = AuthRoles.StudentAffairsAdmin,
                    RecipientCampus = GetReportCampus(root),
                    EventType = routingKey,
                    Title = "Hồ sơ sự kiện đang chờ phê duyệt cuối",
                    Message = $"{GetString(root, "clubName")} đã nộp hồ sơ sự kiện và ngân sách cho kỳ {GetString(root, "period")}."
                }];
            }
        }

        if (routingKey == EventRoutingKeys.BudgetProposalSubmitted)
        {
            var recipients = GetIntArray(root, "recipientUserIds");
            if (recipients.Count > 0)
            {
                return recipients.Select(userId => new Notification
                {
                    RecipientUserId = userId,
                    EventType = routingKey,
                    Title = "Đề xuất ngân sách đang chờ chủ nhiệm xét duyệt",
                    Message = $"{GetString(root, "clubName")} đã nộp đề xuất ngân sách {GetString(root, "requestedAmount")} VNĐ."
                }).ToArray();
            }

            return [new Notification
            {
                RecipientRole = AuthRoles.StudentAffairsAdmin,
                EventType = routingKey,
                Title = "Đề xuất ngân sách đang chờ phê duyệt cuối",
                Message = $"{GetString(root, "clubName")} đã nộp đề xuất ngân sách {GetString(root, "requestedAmount")} VNĐ."
            }];
        }

        return [routingKey switch
        {
            EventRoutingKeys.ClubCreated => new Notification
            {
                RecipientRole = AuthRoles.StudentAffairsAdmin,
                EventType = routingKey,
                Title = "Câu lạc bộ mới được tạo",
                Message = $"{GetString(root, "clubName")} ({GetString(root, "clubCode")}) đã được thêm vào hệ thống."
            },
            EventRoutingKeys.UserRegistered => new Notification
            {
                RecipientUserId = GetInt(root, "userId"),
                EventType = routingKey,
                Title = "Chào mừng đến với FPTU Club Hub",
                Message = $"Xin chào {GetString(root, "fullName")}. Tài khoản thành viên của bạn đã sẵn sàng."
            },
            EventRoutingKeys.ReportSubmitted => new Notification
            {
                RecipientUserId = GetInt(root, "recipientUserId"),
                RecipientRole = GetInt(root, "recipientUserId") is null
                    ? (GetString(root, "status") == "Submitted" ? AuthRoles.ClubManager : AuthRoles.StudentAffairsAdmin)
                    : null,
                RecipientCampus = GetString(root, "status") == "Submitted" ? null : GetReportCampus(root),
                EventType = routingKey,
                Title = GetString(root, "status") == "Submitted" ? "Báo cáo đang chờ chủ nhiệm xét duyệt" : "Báo cáo đang chờ phê duyệt cuối",
                Message = $"{GetString(root, "clubName")} đã nộp báo cáo kỳ {GetString(root, "period")}."
            },
            EventRoutingKeys.ReportApproved => new Notification
            {
                RecipientUserId = GetInt(root, "recipientUserId"),
                EventType = routingKey,
                Title = "Báo cáo đã được phê duyệt",
                Message = $"Báo cáo kỳ {GetString(root, "period")} của {GetString(root, "clubName")} đã được phê duyệt."
            },
            EventRoutingKeys.ReportRejected => new Notification
            {
                RecipientUserId = GetInt(root, "recipientUserId"),
                EventType = routingKey,
                Title = "Báo cáo cần chỉnh sửa",
                Message = $"Báo cáo kỳ {GetString(root, "period")} của {GetString(root, "clubName")} bị từ chối: {GetString(root, "feedback")}"
            },
            EventRoutingKeys.KpiCalculated => new Notification
            {
                RecipientRole = AuthRoles.ClubManager,
                EventType = routingKey,
                Title = "Điểm KPI đã được cập nhật",
                Message = $"Điểm KPI của {GetString(root, "clubName")} trong kỳ {GetString(root, "period")} là {GetString(root, "points")} điểm."
            },
            EventRoutingKeys.BudgetApproved => new Notification
            {
                RecipientUserId = GetInt(root, "recipientUserId"),
                EventType = routingKey,
                Title = "Ngân sách đã được phê duyệt",
                Message = $"Ngân sách của {GetString(root, "clubName")} đã được phê duyệt với số tiền {GetString(root, "approvedAmount")} VNĐ."
            },
            EventRoutingKeys.SettlementOverdue => new Notification
            {
                RecipientRole = AuthRoles.Treasurer,
                EventType = routingKey,
                Title = "Quyết toán quá hạn",
                Message = $"{GetString(root, "clubName")} có quyết toán quá hạn cho đề xuất #{GetString(root, "proposalId")}."
            },
            EventRoutingKeys.ExportCompleted => new Notification
            {
                RecipientUserId = GetInt(root, "requestedByUserId"),
                EventType = routingKey,
                Title = "Tệp xuất đã sẵn sàng",
                Message = $"Tệp xuất {GetString(root, "exportType")} đã sẵn sàng: {GetString(root, "fileName")}."
            },
            EventRoutingKeys.ReportDeadlineReminder => new Notification
            {
                RecipientRole = AuthRoles.StudentAffairsAdmin,
                EventType = routingKey,
                Title = "Nhắc hạn nộp báo cáo",
                Message = $"Một số câu lạc bộ chưa nộp báo cáo cho kỳ {GetString(root, "period")}."
            },
            _ => new Notification
            {
                RecipientRole = AuthRoles.Admin,
                EventType = routingKey,
                Title = "Sự kiện hệ thống",
                Message = "Hệ thống vừa ghi nhận một sự kiện mới."
            }
        }];
    }

    private static string? GetReportCampus(JsonElement root)
    {
        var campus = CampusCodes.Normalize(GetString(root, "campusCode"), "");
        return CampusCodes.FiveCampuses.Contains(campus) ? campus : null;
    }

    internal static string? NotificationTargetPath(string routingKey, JsonElement root)
    {
        if (routingKey == InboxDeadlineReminderEvent.RoutingKey && GetInt(root, "subjectId") is > 0 and var subjectId)
            return GetString(root, "kind") switch
            {
                InboxDeadlineReminderEvent.ActivityStarting => root.TryGetProperty("campusActivity", out var campus)
                    && campus.ValueKind == JsonValueKind.True ? $"/activities/{subjectId}" : $"/activity/{subjectId}",
                InboxDeadlineReminderEvent.ReportDue => $"/reports/{subjectId}",
                InboxDeadlineReminderEvent.ReportingPeriodDue => "/ctsv/clubs?view=reports",
                _ => null
            };
        if (routingKey == EventRoutingKeys.ActivityCreated && GetInt(root, "activityId") is > 0 and var activityId)
            return $"/activity/{activityId}";
        if (routingKey == EventRoutingKeys.ClubCreated && GetInt(root, "clubId") is > 0 and var clubId)
            return $"/club/{clubId}";
        if (routingKey is EventRoutingKeys.ReportCreated or EventRoutingKeys.ReportSubmitted or
                EventRoutingKeys.ReportApproved or EventRoutingKeys.ReportRejected &&
            GetInt(root, "reportId") is > 0 and var reportId)
            return $"/reports/{reportId}";
        if (routingKey == EventRoutingKeys.ReportDeadlineReminder) return "/ctsv/clubs?view=reports";
        if (routingKey != ClubReportHub.Shared.Events.ExperienceRoutingKeys.Notification) return null;

        var path = GetString(root, "targetPath");
        var kind = GetString(root, "kind");
        if (kind == "SEMESTER_TRANSITION_PREPARATION" && path == "/ctsv/semesters?view=rollover") return path;
        if (path is "/my-clubs" or "/v2/my-clubs")
            return kind.StartsWith("EMERGENCY_", StringComparison.Ordinal) ? "/my-clubs?section=nominations" :
                kind == "CLUB_INVITATION" ? "/my-clubs?section=applications" : "/my-clubs";
        const string activityPrefix = "/activities/";
        if (path.StartsWith(activityPrefix, StringComparison.Ordinal) &&
            int.TryParse(path.AsSpan(activityPrefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0)
            return $"/activity/{id}";
        return path.StartsWith("/contributions/", StringComparison.Ordinal) && Guid.TryParse(path[15..], out _)
            ? "/personal-experience" : null;
    }

    private static string GetString(JsonElement root, string property)
    {
        return root.TryGetProperty(property, out var value) ? value.ToString() : string.Empty;
    }

    private static int? GetInt(JsonElement root, string property)
    {
        return root.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number) ? number : null;
    }

    private static IReadOnlyList<int> GetIntArray(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out _))
            .Select(item => item.GetInt32())
            .Where(id => id > 0)
            .Distinct()
            .ToArray();
    }
}
