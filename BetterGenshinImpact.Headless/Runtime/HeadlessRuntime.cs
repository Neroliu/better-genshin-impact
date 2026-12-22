using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.GameTask.SoloTask.Execution;
using BetterGenshinImpact.Headless.CdpCloud;
using BetterGenshinImpact.Headless.NativeCloud;
using BetterGenshinImpact.Headless.Server;
using BetterGenshinImpact.Pulonia.Models;
using BetterGenshinImpact.Pulonia.Services;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.Service.Notification;
using BetterGenshinImpact.Service.Notification.Model;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Headless.Runtime;

public sealed class HeadlessTaskFailureException : Exception
{
    public HeadlessTaskFailureException(string errorCode, string message, int exitCode = 1, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? "TASK_FAILED" : errorCode;
        ExitCode = exitCode == 0 ? 1 : exitCode;
    }

    public string ErrorCode { get; }
    public int ExitCode { get; }
}

public sealed class HeadlessRunRecord
{
    public string RunId { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string AccountTag { get; init; } = "default";
    public List<string> Tasks { get; init; } = new();
    public string? PlanId { get; init; }
    public string Status { get; set; } = "running"; // running | succeeded | failed | cancelled
    public string CurrentTask { get; set; } = string.Empty;
    public List<string> CompletedTasks { get; } = new();
    public string StartedAt { get; init; } = DateTimeOffset.UtcNow.ToString("O");
    public string? FinishedAt { get; set; }
    public string? Error { get; set; }
    public string? ErrorCode { get; set; }
    public int? ExitCode { get; set; }
    public string LastResult { get; set; } = string.Empty;
    public CloudQuotaInfo? CloudQuota { get; set; }
}

/// <summary>
/// BetterGI 无头运行时协调器：统一封装任务目录、单/多任务串行执行、Pulonia 计划、配置读写、云原神会话与日志历史。
/// </summary>
public sealed class HeadlessRuntime
{
    private readonly IConfigService _configService;
    private readonly SoloTaskRegistry _soloRegistry;
    private readonly SoloTaskExecutionService _soloExecution;
    private readonly IPuloniaTaskService _puloniaService;
    private readonly PuloniaTaskStore _puloniaStore;
    private readonly GameRuntimeService _gameRuntimeService;
    private readonly TaskStopService _taskStopService;
    private readonly NotificationService _notificationService;
    private readonly ILogger<HeadlessRuntime> _logger;

    private readonly object _runLock = new();
    private HeadlessRunRecord? _activeRun;
    private HeadlessRunRecord? _lastRun;
    private CancellationTokenSource? _activeCts;
    private readonly List<HeadlessRunRecord> _history = new();

    private static readonly string[] SecretKeyHints =
    {
        "token", "secret", "password", "apikey", "api_key", "secretkey", "accesskey", "appkey",
        "privatekey", "sendkey", "serverchan", "webhook", "cookie", "bark", "telegram"
    };

    public HeadlessRuntime(
        string dataDir,
        HeadlessSettingsStore settingsStore,
        HeadlessLogHub logHub,
        CdpBrowserSession browserSession,
        CloudGenshinLoginService loginService,
        LoginBrowserHolder loginBrowserHolder,
        RemoteOperatorService operatorService,
        IConfigService configService,
        SoloTaskRegistry soloRegistry,
        SoloTaskExecutionService soloExecution,
        IPuloniaTaskService puloniaService,
        PuloniaTaskStore puloniaStore,
        GameRuntimeService gameRuntimeService,
        TaskStopService taskStopService,
        NotificationService notificationService,
        ILogger<HeadlessRuntime> logger,
        NativeRuntimeProvider? nativeRuntimeProvider = null)
    {
        DataDir = dataDir;
        SettingsStore = settingsStore;
        LogHub = logHub;
        BrowserSession = browserSession;
        LoginService = loginService;
        LoginBrowserSession = loginBrowserHolder.Session;
        DedicatedLoginService = loginBrowserHolder.LoginService;
        HasDedicatedLoginBrowser = loginBrowserHolder.IsDedicated;
        OperatorService = operatorService;
        NativeRuntimeProvider = nativeRuntimeProvider;
        _configService = configService;
        _soloRegistry = soloRegistry;
        _soloExecution = soloExecution;
        _puloniaService = puloniaService;
        _puloniaStore = puloniaStore;
        _gameRuntimeService = gameRuntimeService;
        _taskStopService = taskStopService;
        _notificationService = notificationService;
        _logger = logger;
        LoginService.QuotaObserved += OnTaskQuotaObserved;
        if (NativeRuntimeProvider is not null)
        {
            NativeRuntimeProvider.QuotaObserved += OnTaskQuotaObserved;
        }
    }

    private void OnTaskQuotaObserved(CloudQuotaInfo quota)
    {
        if (!quota.Checked) return;
        lock (_runLock)
        {
            if (_activeRun is not null)
            {
                _activeRun.CloudQuota = quota;
            }
        }
    }

    public string DataDir { get; }
    public HeadlessSettingsStore SettingsStore { get; }
    public HeadlessLogHub LogHub { get; }
    public CdpBrowserSession BrowserSession { get; }
    public CloudGenshinLoginService LoginService { get; }
    public CdpBrowserSession LoginBrowserSession { get; }
    public CloudGenshinLoginService DedicatedLoginService { get; }
    public bool HasDedicatedLoginBrowser { get; }
    public RemoteOperatorService OperatorService { get; }
    public NativeRuntimeProvider? NativeRuntimeProvider { get; }

    public object ListTasks()
    {
        var soloTasks = _soloRegistry.All.Select(d => new Dictionary<string, object?>
        {
            ["id"] = d.TaskId,
            ["name"] = d.DisplayName,
            ["group"] = d.Group,
            ["description"] = HeadlessTaskConfigSchema.GetTaskDescription(d.TaskId, d.Description),
            ["order"] = d.Order,
            ["kind"] = "solo_task",
            ["config_count"] = HeadlessTaskConfigSchema.GetEstimatedFieldCount(d.TaskId, ResolveConfigSectionName(d.TaskId))
        }).ToList();

        var oneDragonConfigs = ListOneDragonConfigNames();
        var plans = ListPuloniaPlans();

        return new Dictionary<string, object?>
        {
            ["tasks"] = soloTasks,
            ["one_dragon_configs"] = oneDragonConfigs,
            ["plans"] = plans
        };
    }

    public List<string> ListOneDragonConfigNames()
    {
        var dir = Global.Absolute(@"User\OneDragon");
        if (!Directory.Exists(dir)) return new List<string>();
        return Directory.GetFiles(dir, "*.json")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public List<Dictionary<string, object?>> ListPuloniaPlans()
    {
        try
        {
            return _puloniaStore.ListPlansAsync().GetAwaiter().GetResult()
                .Select(p => new Dictionary<string, object?>
                {
                    ["id"] = p.Id,
                    ["name"] = p.Name,
                    ["account_id"] = p.AccountId
                })
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "加载 Pulonia 任务计划列表失败");
            return new List<Dictionary<string, object?>>();
        }
    }

    public string ResolveTaskId(string nameOrId)
    {
        var key = (nameOrId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(key)) return "one_dragon";

        if (key.StartsWith("one_dragon:", StringComparison.OrdinalIgnoreCase))
        {
            var suffix = key["one_dragon:".Length..].Trim();
            return string.IsNullOrEmpty(suffix) ? "one_dragon" : $"one_dragon:{suffix}";
        }

        if (_soloRegistry.TryGet(key, out var exact)) return exact.TaskId;

        var byLower = _soloRegistry.All.FirstOrDefault(d =>
            string.Equals(d.TaskId, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(d.DisplayName, key, StringComparison.OrdinalIgnoreCase));
        if (byLower is not null) return byLower.TaskId;

        // 常见别名映射（对齐 CloudGameManager / 快捷指令）
        return key.ToLowerInvariant() switch
        {
            "main" or "daily" or "dailytask" or "一条龙" => "one_dragon",
            "resin" or "体力" or "体力计划" => "resin_plan",
            "domain" or "秘境" or "自动秘境" => "auto_domain",
            "boss" or "首领" or "自动首领讨伐" => "auto_boss",
            "leyline" or "地脉" or "地脉花" => "auto_ley_line_outcrop",
            "mail" or "邮件" or "claim_mail_rewards" => "claim_mail",
            "craft" or "浓缩树脂" or "go_to_crafting_bench" => "craft_condensed_resin",
            "reward" or "每日奖励" => "claim_daily_rewards",
            "pot" or "尘歌壶" or "go_to_serenitea_pot" => "serenitea_pot_rewards",
            "bp" or "纪行" or "claim_battle_pass_rewards" => "claim_battle_pass",
            "encounter" or "历练点" => "claim_encounter_points",
            "fight" or "战斗" => "auto_fight",
            "wood" or "伐木" => "auto_wood",
            "fish" or "钓鱼" => "auto_fishing",
            _ => key
        };
    }

    public HeadlessRunRecord StartTasks(
        IEnumerable<string> tasks,
        string accountTag = "default",
        string? planId = null,
        string? oneDragonConfig = null,
        JObject? taskParameters = null,
        bool exitBrowserAfter = false,
        bool notify = false)
    {
        var safeAccount = CdpBrowserSession.SanitizeAccountTag(accountTag);
        var resolvedTasks = tasks
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(ResolveTaskId)
            .ToList();

        if (string.IsNullOrWhiteSpace(planId) && resolvedTasks.Count == 0)
        {
            resolvedTasks.Add("one_dragon");
        }

        // 校验非计划模式下的每个 taskId 是否已注册
        if (string.IsNullOrWhiteSpace(planId))
        {
            foreach (var tid in resolvedTasks)
            {
                if (tid.StartsWith("one_dragon:", StringComparison.OrdinalIgnoreCase))
                {
                    var odName = tid["one_dragon:".Length..].Trim();
                    _ = ResolveOneDragonConfigPath(odName);
                    continue;
                }
                if (!_soloRegistry.TryGet(tid, out _))
                {
                    throw new ArgumentException($"未注册的 BetterGI 任务: {tid}");
                }
            }
        }

        HeadlessRunRecord record;
        CancellationTokenSource cts;
        lock (_runLock)
        {
            if (_activeRun is not null)
            {
                throw new InvalidOperationException($"已有任务正在运行: {_activeRun.CurrentTask} (run_id={_activeRun.RunId})");
            }

            record = new HeadlessRunRecord
            {
                AccountTag = safeAccount,
                Tasks = resolvedTasks,
                PlanId = planId,
                CurrentTask = !string.IsNullOrWhiteSpace(planId) ? $"plan:{planId}" : resolvedTasks[0],
                Status = "running"
            };
            cts = new CancellationTokenSource();
            _activeRun = record;
            _activeCts = cts;
        }

        _ = Task.Run(() => ExecuteRunAsync(record, oneDragonConfig, taskParameters, exitBrowserAfter, notify, cts.Token));
        return record;
    }

    private async Task ExecuteRunAsync(
        HeadlessRunRecord record,
        string? oneDragonConfig,
        JObject? taskParameters,
        bool exitBrowserAfter,
        bool notify,
        CancellationToken ct)
    {
        var useNativeTransport = false;
        try
        {
            _logger.LogInformation("开始执行 BetterGI 无头任务 run_id={RunId}, account={Account}, tasks={Tasks}, plan={Plan}",
                record.RunId, record.AccountTag, string.Join(",", record.Tasks), record.PlanId ?? "-");

            NativeRuntimeProvider?.SetActiveAccountTag(record.AccountTag);
            useNativeTransport = NativeRuntimeProvider is not null
                                 && await NativeRuntimeProvider.ShouldUseNativeAsync(ct).ConfigureAwait(false);

            if (!useNativeTransport)
            {
                // 1. 准备对应账号的云原神浏览器会话
                await BrowserSession.EnsureStartedAsync(DataDir, record.AccountTag, navigateIfNeeded: true, ct)
                    .ConfigureAwait(false);

                // 1.5 大厅配额预检：若已渲染并确认无畅玩卡且可用时长为 0，立即终止避免挂起
                if (!BrowserSession.IsGameReady)
                {
                    var initStatus = await LoginService.GetStatusAsync(ct).ConfigureAwait(false);
                    if (initStatus.GetValueOrDefault("cloud_quota") is CloudQuotaInfo initQuota && initQuota.Checked)
                    {
                        lock (_runLock)
                        {
                            record.CloudQuota = initQuota;
                        }
                        if (initQuota.Exhausted)
                        {
                            throw new HeadlessTaskFailureException(
                                CloudQuotaInfo.NoPlaytimeErrorCode,
                                CloudQuotaInfo.NoPlaytimeErrorMessage,
                                exitCode: CloudQuotaInfo.NoPlaytimeExitCode);
                        }
                    }
                }
            }

            // 2. 若指定了 Pulonia 任务计划，走 Pulonia 协调器
            if (!string.IsNullOrWhiteSpace(record.PlanId))
            {
                record.CurrentTask = $"plan:{record.PlanId}";
                var runId = await _puloniaService.EnqueueAsync(new PuloniaTaskRequest
                {
                    PlanId = record.PlanId,
                    Source = "headless_api"
                }, ct).ConfigureAwait(false);
                var runView = await _puloniaService.WaitForCompletionAsync(runId, ct).ConfigureAwait(false);
                if (runView.Status.ToString().Contains("Fail", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Pulonia 计划执行失败 ({runView.Status})");
                }
                record.CompletedTasks.Add(record.CurrentTask);
            }
            else
            {
                // 3. 逐个执行 BetterGI SoloTask
                foreach (var taskId in record.Tasks)
                {
                    ct.ThrowIfCancellationRequested();
                    record.CurrentTask = taskId;

                    var actualTaskId = taskId;
                    string? effectiveOneDragonConfig = oneDragonConfig;
                    if (taskId.StartsWith("one_dragon:", StringComparison.OrdinalIgnoreCase))
                    {
                        actualTaskId = "one_dragon";
                        effectiveOneDragonConfig = taskId["one_dragon:".Length..].Trim();
                    }

                    JObject? paramObj = null;
                    if (HeadlessTaskConfigSchema.IsParamBackedTask(actualTaskId))
                    {
                        var savedParams = SettingsStore.GetTaskParams(actualTaskId);
                        if (savedParams.Count > 0)
                        {
                            paramObj = JObject.Parse(savedParams.ToJsonString());
                            if (actualTaskId == "craft_condensed_resin"
                                && paramObj["craft_count"] is JValue ccVal
                                && ccVal.Type == JTokenType.Integer
                                && ccVal.Value<int>() <= 0)
                            {
                                paramObj.Remove("craft_count");
                            }
                        }
                    }

                    if (taskParameters is not null)
                    {
                        paramObj ??= new JObject();
                        paramObj.Merge(taskParameters.DeepClone(), new JsonMergeSettings
                        {
                            MergeArrayHandling = MergeArrayHandling.Replace
                        });
                    }

                    if (actualTaskId == "one_dragon" && !string.IsNullOrWhiteSpace(effectiveOneDragonConfig))
                    {
                        paramObj ??= new JObject();
                        paramObj["config_name"] = effectiveOneDragonConfig;
                    }

                    var descriptor = _soloRegistry.Get(actualTaskId);
                    var param = paramObj is null
                        ? descriptor.CreateDefaultParam()
                        : descriptor.DeserializeParam(paramObj.ToString(Formatting.None));

                    var result = await new TaskRunner().RunSoloTaskAsync(
                        descriptor,
                        param,
                        onStarted: () => { },
                        config: _configService.Read(),
                        requestToken: ct).ConfigureAwait(false);

                    if (result.Outcome == SoloTaskRunOutcome.Cancelled)
                    {
                        throw new OperationCanceledException(result.ErrorMessage ?? "任务已取消");
                    }
                    if (result.Outcome is SoloTaskRunOutcome.Faulted or SoloTaskRunOutcome.Rejected)
                    {
                        var errMsg = result.ErrorMessage ?? $"任务 {taskId} 执行失败 ({result.Outcome})";
                        if (errMsg.Contains(CloudQuotaInfo.NoPlaytimeErrorCode, StringComparison.OrdinalIgnoreCase)
                            || errMsg.Contains(CloudQuotaInfo.NoPlaytimeErrorMessage, StringComparison.Ordinal))
                        {
                            throw new HeadlessTaskFailureException(
                                CloudQuotaInfo.NoPlaytimeErrorCode,
                                CloudQuotaInfo.NoPlaytimeErrorMessage,
                                exitCode: CloudQuotaInfo.NoPlaytimeExitCode);
                        }
                        if (errMsg.Contains("LOGIN_REQUIRED", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new HeadlessTaskFailureException("LOGIN_REQUIRED", errMsg, exitCode: 21);
                        }
                        if (errMsg.Contains("QUEUE_TIMEOUT", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new HeadlessTaskFailureException("QUEUE_TIMEOUT", errMsg, exitCode: 124);
                        }
                        if (errMsg.Contains("GAME_NOT_READY", StringComparison.OrdinalIgnoreCase)
                            || errMsg.Contains("RUNTIME_UNAVAILABLE", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new HeadlessTaskFailureException("GAME_NOT_READY", errMsg, exitCode: 22);
                        }
                        throw new InvalidOperationException(errMsg);
                    }
                    if (result.TaskResult is { Kind: SoloTaskResultKind.Failed })
                    {
                        throw new InvalidOperationException(result.TaskResult.Message ?? $"任务 {taskId} 失败 ({result.TaskResult.ReasonCode})");
                    }

                    record.CompletedTasks.Add(taskId);
                }
            }

            record.Status = "succeeded";
            record.LastResult = "completed";
            record.ExitCode = 0;
            record.FinishedAt = DateTimeOffset.UtcNow.ToString("O");
            _logger.LogInformation("BetterGI 无头任务执行成功: run_id={RunId}", record.RunId);
        }
        catch (OperationCanceledException)
        {
            record.Status = "cancelled";
            record.LastResult = "stopped";
            record.Error = "任务已停止";
            record.ErrorCode = "CANCELLED";
            record.ExitCode = 130;
            record.FinishedAt = DateTimeOffset.UtcNow.ToString("O");
            _logger.LogWarning("BetterGI 无头任务已取消: run_id={RunId}", record.RunId);
        }
        catch (HeadlessTaskFailureException hex)
        {
            var isNoPlaytime = string.Equals(hex.ErrorCode, CloudQuotaInfo.NoPlaytimeErrorCode, StringComparison.OrdinalIgnoreCase);
            record.Status = "failed";
            record.LastResult = isNoPlaytime
                ? "no_playtime"
                : (string.Equals(hex.ErrorCode, "LOGIN_REQUIRED", StringComparison.OrdinalIgnoreCase) ? "login_required" : "failed");
            record.Error = isNoPlaytime ? CloudQuotaInfo.NoPlaytimeErrorMessage : hex.Message;
            record.ErrorCode = hex.ErrorCode;
            record.ExitCode = hex.ExitCode;
            if (isNoPlaytime)
            {
                lock (_runLock)
                {
                    if (record.CloudQuota is null || !record.CloudQuota.Exhausted)
                    {
                        var observedQuota = (NativeRuntimeProvider?.LastCloudQuota is { Exhausted: true } nq ? nq : null)
                                            ?? (LoginService.LastCloudQuota is { Exhausted: true } lq ? lq : null);
                        record.CloudQuota = observedQuota
                            ?? CloudQuotaInfo.CreateExhausted(CloudQuotaInfo.NoPlaytimeErrorMessage);
                    }
                }
            }
            record.FinishedAt = DateTimeOffset.UtcNow.ToString("O");
            _logger.LogWarning("BetterGI 无头任务执行失败: run_id={RunId}, code={Code}, exit={Exit}, error={Error}",
                record.RunId, hex.ErrorCode, hex.ExitCode, record.Error);
        }
        catch (Exception ex)
        {
            record.Status = "failed";
            record.LastResult = "failed";
            record.Error = ex.GetBaseException().Message;
            record.ErrorCode = "TASK_FAILED";
            record.ExitCode = 1;
            record.FinishedAt = DateTimeOffset.UtcNow.ToString("O");
            _logger.LogError(ex, "BetterGI 无头任务执行失败: run_id={RunId}", record.RunId);
        }
        finally
        {
            try { InputHub.ReleaseAll(); } catch { }
            try { await _gameRuntimeService.StopAsync().ConfigureAwait(false); } catch { }

            if (exitBrowserAfter || string.Equals(record.LastResult, "no_playtime", StringComparison.OrdinalIgnoreCase))
            {
                if (useNativeTransport && NativeRuntimeProvider is not null)
                {
                    try
                    {
                        await NativeRuntimeProvider.CloseActiveSessionAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch { }
                }
                else
                {
                    try
                    {
                        await BrowserSession.StopAsync(closeOwnedBrowser: !BrowserSession.IsSharedCdpMode)
                            .ConfigureAwait(false);
                    }
                    catch { }
                }
            }

            if (notify)
            {
                try
                {
                    await SendTestNotificationAsync($"BetterGI 任务{record.Status}: {string.Join(", ", record.Tasks)} {record.Error ?? ""}")
                        .ConfigureAwait(false);
                }
                catch { }
            }

            lock (_runLock)
            {
                _lastRun = record;
                _history.Insert(0, record);
                if (_history.Count > 50) _history.RemoveRange(50, _history.Count - 50);
                if (ReferenceEquals(_activeRun, record))
                {
                    _activeRun = null;
                    _activeCts?.Dispose();
                    _activeCts = null;
                }
            }
        }
    }

    public async Task StopActiveTaskAsync()
    {
        CancellationTokenSource? cts;
        lock (_runLock)
        {
            cts = _activeCts;
        }

        try { cts?.Cancel(); } catch { }
        try { _taskStopService.StopAll(TaskStopReason.UserRequested); } catch { }
        try { InputHub.ReleaseAll(); } catch { }
        try { await _gameRuntimeService.StopAsync().ConfigureAwait(false); } catch { }
    }

    public Dictionary<string, object?> GetTaskStatus()
    {
        lock (_runLock)
        {
            var cur = _activeRun;
            var last = cur ?? _lastRun;
            return new Dictionary<string, object?>
            {
                ["running"] = cur is not null,
                ["run_id"] = last?.RunId,
                ["status"] = cur is not null ? "running" : (last?.Status ?? "idle"),
                ["current_task"] = cur?.CurrentTask ?? string.Empty,
                ["tasks"] = last?.Tasks ?? new List<string>(),
                ["completed_tasks"] = last?.CompletedTasks ?? new List<string>(),
                ["account_tag"] = last?.AccountTag ?? BrowserSession.ActiveAccountTag,
                ["started_at"] = last?.StartedAt,
                ["finished_at"] = cur is null ? last?.FinishedAt : null,
                ["last_task"] = _lastRun?.Tasks.FirstOrDefault() ?? _lastRun?.PlanId ?? string.Empty,
                ["last_result"] = cur is null ? (_lastRun?.LastResult ?? string.Empty) : string.Empty,
                ["last_error"] = cur is null ? _lastRun?.Error : null,
                ["last_error_code"] = cur is null ? _lastRun?.ErrorCode : null,
                ["last_exit_code"] = cur is null ? _lastRun?.ExitCode : null,
                ["cloud_quota"] = cur is not null ? (cur.CloudQuota ?? LoginService.LastCloudQuota) : _lastRun?.CloudQuota
            };
        }
    }

    public List<HeadlessRunRecord> ListRuns(int limit = 20)
    {
        lock (_runLock)
        {
            var list = new List<HeadlessRunRecord>();
            if (_activeRun is not null) list.Add(_activeRun);
            list.AddRange(_history.Take(Math.Max(1, limit)));
            return list;
        }
    }

    public HeadlessRunRecord? GetRun(string runId)
    {
        lock (_runLock)
        {
            if (_activeRun?.RunId == runId) return _activeRun;
            return _history.FirstOrDefault(r => r.RunId == runId);
        }
    }

    public List<string> ListConfigNames()
    {
        var names = new List<string> { "config", "headless_settings" };
        foreach (var od in ListOneDragonConfigNames())
        {
            names.Add($"one_dragon:{od}");
        }
        return names;
    }

    public JsonNode ReadConfig(string name, bool maskSecrets = true)
    {
        if (string.Equals(name, "headless_settings", StringComparison.OrdinalIgnoreCase))
        {
            return SettingsStore.GetSnapshot(maskSecrets);
        }

        if (name.StartsWith("one_dragon:", StringComparison.OrdinalIgnoreCase))
        {
            var odName = name["one_dragon:".Length..];
            var path = ResolveOneDragonConfigPath(odName);
            if (!File.Exists(path)) throw new FileNotFoundException($"未找到一条龙配置: {odName}");
            return JsonNode.Parse(File.ReadAllText(path)) ?? new JsonObject();
        }

        if (string.Equals(name, "config", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "config.json", StringComparison.OrdinalIgnoreCase))
        {
            var all = _configService.Read();
            var rawJson = System.Text.Json.JsonSerializer.Serialize(all, ConfigService.JsonOptions);
            var node = JsonNode.Parse(rawJson) ?? new JsonObject();
            if (maskSecrets) MaskSecretNodes(node);
            return node;
        }

        throw new FileNotFoundException($"未知的配置名称: {name}");
    }

    public JsonNode WriteConfig(string name, JsonObject patch)
    {
        if (string.Equals(name, "headless_settings", StringComparison.OrdinalIgnoreCase))
        {
            return SettingsStore.Update(patch);
        }

        if (name.StartsWith("one_dragon:", StringComparison.OrdinalIgnoreCase))
        {
            var odName = name["one_dragon:".Length..];
            var path = ResolveOneDragonConfigPath(odName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, patch.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
            File.Move(tmp, path, overwrite: true);
            return patch;
        }

        if (string.Equals(name, "config", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "config.json", StringComparison.OrdinalIgnoreCase))
        {
            var all = _configService.Read();
            var currentJson = System.Text.Json.JsonSerializer.Serialize(all, ConfigService.JsonOptions);
            var currentNode = JsonNode.Parse(currentJson) as JsonObject ?? new JsonObject();
            var incomingNode = patch.DeepClone() as JsonObject ?? new JsonObject();
            StripMaskedSecretsNode(incomingNode);
            MergeJsonObjectsCaseInsensitive(currentNode, incomingNode);

            var mergedConfig = System.Text.Json.JsonSerializer.Deserialize<AllConfig>(
                                   currentNode.ToJsonString(), ConfigService.JsonOptions)
                               ?? throw new InvalidOperationException("合并后的 config.json 反序列化失败");

            // 无头 Linux 环境固定保持 CPU 推理与禁用 Ncnn，避免外部配置误改导致运行时崩溃
            mergedConfig.HardwareAccelerationConfig ??= new();
            mergedConfig.HardwareAccelerationConfig.InferenceDevice = Core.Recognition.ONNX.InferenceDeviceType.Cpu;
            mergedConfig.HardwareAccelerationConfig.Ncnn ??= new();
            mergedConfig.HardwareAccelerationConfig.Ncnn.UseOcr = false;
            mergedConfig.HardwareAccelerationConfig.Ncnn.UseYolo = false;

            ApplyAllConfigProperties(mergedConfig, _configService.Get());
            _configService.Save();
            return ReadConfig("config", maskSecrets: true);
        }

        throw new FileNotFoundException($"未知的配置名称: {name}");
    }

    public JsonObject GetTaskConfig(string taskId)
    {
        var resolved = ResolveTaskId(taskId);

        // 1. 一条龙任务（one_dragon 或 one_dragon:<方案名>）
        if (HeadlessTaskConfigSchema.IsOneDragonTask(resolved))
        {
            var (odName, flowConfig) = LoadOrDefaultOneDragonConfig(resolved);
            var displayName = resolved.StartsWith("one_dragon:", StringComparison.OrdinalIgnoreCase)
                ? $"一条龙 ({odName})"
                : GetTaskDisplayName("one_dragon");
            return HeadlessTaskConfigSchema.BuildOneDragonTaskConfigResponse(resolved, displayName, odName, flowConfig);
        }

        // 2. 参数驱动的日常独立任务（claim_daily_rewards / craft_condensed_resin / serenitea_pot_rewards）
        if (HeadlessTaskConfigSchema.IsParamBackedTask(resolved))
        {
            var savedParams = SettingsStore.GetTaskParams(resolved);
            return HeadlessTaskConfigSchema.BuildParamTaskConfigResponse(
                resolved,
                GetTaskDisplayName(resolved),
                savedParams);
        }

        // 3. AllConfig 独立配置节任务
        var sectionName = ResolveConfigSectionName(resolved);
        var allNode = ReadConfig("config", maskSecrets: true) as JsonObject ?? new JsonObject();
        if (sectionName is not null && TryGetPropertyCaseInsensitive(allNode, sectionName, out _, out var sectionNode)
            && sectionNode is JsonObject sectionObj)
        {
            return HeadlessTaskConfigSchema.BuildSectionTaskConfigResponse(
                resolved,
                GetTaskDisplayName(resolved),
                sectionName,
                sectionObj);
        }

        return new JsonObject
        {
            ["task_id"] = resolved,
            ["name"] = GetTaskDisplayName(resolved),
            ["section"] = sectionName,
            ["config"] = new JsonObject(),
            ["fields"] = new JsonArray()
        };
    }

    public JsonObject UpdateTaskConfig(string taskId, JsonObject patch)
    {
        var resolved = ResolveTaskId(taskId);

        // 1. 一条龙配置写入（完全兼容 BetterGI User/OneDragon/{name}.json）
        if (HeadlessTaskConfigSchema.IsOneDragonTask(resolved))
        {
            var (odName, flowConfig) = LoadOrDefaultOneDragonConfig(resolved);
            var incoming = patch.DeepClone() as JsonObject ?? new JsonObject();
            List<string>? enabledTasksUpdate = null;

            if (TryGetPropertyCaseInsensitive(incoming, "EnabledTasks", out var enabledKey, out var enabledNode))
            {
                enabledTasksUpdate = new List<string>();
                if (enabledNode is JsonArray arr)
                {
                    foreach (var el in arr)
                    {
                        if (el is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                        {
                            enabledTasksUpdate.Add(s.Trim());
                        }
                    }
                }
                incoming.Remove(enabledKey);
            }

            if (TryGetPropertyCaseInsensitive(incoming, nameof(OneDragonFlowConfig.SecretTreasureObjects), out var stKey, out var stNode)
                && stNode is JsonArray stArr)
            {
                var normalized = HeadlessTaskConfigSchema.NormalizeSecretTreasureObjects(
                    stArr.Select(el => el is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : string.Empty));
                incoming[stKey] = new JsonArray(normalized.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
            }

            // 合并其余 OneDragonFlowConfig 字段并反序列化校验
            var currentNode = JsonNode.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(flowConfig)) as JsonObject ?? new JsonObject();
            MergeJsonObjectsCaseInsensitive(currentNode, incoming);
            var updatedFlow = Newtonsoft.Json.JsonConvert.DeserializeObject<OneDragonFlowConfig>(currentNode.ToJsonString())
                              ?? throw new InvalidOperationException("一条龙配置反序列化失败");
            updatedFlow.Name = odName;
            HeadlessTaskConfigSchema.EnsureOneDragonTasksPopulated(updatedFlow);

            if (enabledTasksUpdate is not null)
            {
                HeadlessTaskConfigSchema.ApplyOneDragonEnabledTasks(updatedFlow, enabledTasksUpdate);
            }

            OneDragonFlowConfigStore.Write(updatedFlow);

            // 若当前全局未选定一条龙配置，自动绑定为本次保存的方案，确保 OneDragonTask 执行生效
            if (string.Equals(resolved, "one_dragon", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(_configService.Get().SelectedOneDragonFlowConfigName))
            {
                _configService.Get().SelectedOneDragonFlowConfigName = odName;
                _configService.Save();
            }

            return GetTaskConfig(resolved);
        }

        // 2. 参数驱动的日常任务配置持久化
        if (HeadlessTaskConfigSchema.IsParamBackedTask(resolved))
        {
            var defaults = HeadlessTaskConfigSchema.BuildDefaultParamObject(resolved);
            var normalizedPatch = new JsonObject();
            foreach (var kv in patch)
            {
                if (kv.Value is null) continue;
                var canonicalKey = defaults.Select(d => d.Key)
                    .FirstOrDefault(k => string.Equals(k, kv.Key, StringComparison.OrdinalIgnoreCase)
                                         || string.Equals(k, HeadlessTaskConfigSchema.ToSnakeCase(kv.Key), StringComparison.OrdinalIgnoreCase));
                if (canonicalKey is null) continue;

                if (resolved == "serenitea_pot_rewards"
                    && canonicalKey == "secret_treasure_objects"
                    && kv.Value is JsonArray stArr)
                {
                    var normalized = HeadlessTaskConfigSchema.NormalizeSecretTreasureObjects(
                        stArr.Select(el => el is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : string.Empty));
                    normalizedPatch[canonicalKey] = new JsonArray(normalized.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
                }
                else
                {
                    normalizedPatch[canonicalKey] = kv.Value.DeepClone();
                }
            }

            SettingsStore.UpdateTaskParams(resolved, normalizedPatch);
            return GetTaskConfig(resolved);
        }

        // 3. AllConfig 全局配置节写入
        var sectionName = ResolveConfigSectionName(resolved)
            ?? throw new ArgumentException($"任务 {resolved} 没有独立全局配置节，请直接编辑 config");
        var wrapped = new JsonObject { [sectionName] = patch.DeepClone() };
        WriteConfig("config", wrapped);
        return GetTaskConfig(resolved);
    }

    private string GetTaskDisplayName(string taskId)
    {
        if (_soloRegistry.TryGet(taskId, out var desc) && !string.IsNullOrWhiteSpace(desc.DisplayName))
        {
            return desc.DisplayName;
        }
        return taskId;
    }

    private (string ConfigName, OneDragonFlowConfig Config) LoadOrDefaultOneDragonConfig(string resolvedTaskId)
    {
        string configName;
        if (resolvedTaskId.StartsWith("one_dragon:", StringComparison.OrdinalIgnoreCase))
        {
            configName = resolvedTaskId["one_dragon:".Length..].Trim();
            _ = ResolveOneDragonConfigPath(configName);
        }
        else
        {
            var selected = _configService.Read().SelectedOneDragonFlowConfigName?.Trim();
            var existingNames = ListOneDragonConfigNames();
            if (!string.IsNullOrWhiteSpace(selected)
                && existingNames.Contains(selected, StringComparer.OrdinalIgnoreCase))
            {
                configName = existingNames.First(n => string.Equals(n, selected, StringComparison.OrdinalIgnoreCase));
            }
            else if (existingNames.Count > 0)
            {
                configName = existingNames[0];
            }
            else if (!string.IsNullOrWhiteSpace(selected))
            {
                configName = selected;
            }
            else
            {
                configName = "默认配置";
            }
            _ = ResolveOneDragonConfigPath(configName);
        }

        OneDragonFlowConfig? loaded = null;
        try
        {
            loaded = OneDragonFlowConfigStore.Load(configName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取一条龙配置 {Name} 失败，回退默认配置", configName);
        }

        var cfg = loaded ?? HeadlessTaskConfigSchema.CreateDefaultOneDragonConfig(configName);
        if (string.IsNullOrWhiteSpace(cfg.Name))
        {
            cfg.Name = configName;
        }
        HeadlessTaskConfigSchema.EnsureOneDragonTasksPopulated(cfg);
        return (configName, cfg);
    }

    public async Task SendTestNotificationAsync(string message = "BetterGI Headless 测试通知")
    {
        var data = new BaseNotificationData
        {
            Event = "HeadlessTest",
            Message = message,
            Timestamp = DateTime.Now
        };
        await _notificationService.NotifyAllNotifiersAsync(data).ConfigureAwait(false);
    }

    private static string ResolveOneDragonConfigPath(string odName)
    {
        var trimmed = (odName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)
            || trimmed.Contains('/')
            || trimmed.Contains('\\')
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"非法的一条龙配置名称: {odName}");
        }

        var baseDir = Path.GetFullPath(Global.Absolute(@"User\OneDragon"));
        var fullPath = Path.GetFullPath(OneDragonFlowConfigStore.GetFilePath(trimmed));
        var basePrefix = baseDir.EndsWith(Path.DirectorySeparatorChar)
            ? baseDir
            : baseDir + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(basePrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"配置路径超出允许目录: {odName}");
        }
        return fullPath;
    }

    private static string? ResolveConfigSectionName(string taskId)
    {
        var propName = taskId switch
        {
            "auto_domain" => nameof(AllConfig.AutoDomainConfig),
            "auto_fight" => nameof(AllConfig.AutoFightConfig),
            "auto_boss" => nameof(AllConfig.AutoBossConfig),
            "auto_ley_line_outcrop" => nameof(AllConfig.AutoLeyLineOutcropConfig),
            "auto_stygian_onslaught" => nameof(AllConfig.AutoStygianOnslaughtConfig),
            "auto_wood" => nameof(AllConfig.AutoWoodConfig),
            "auto_fishing" => nameof(AllConfig.AutoFishingConfig),
            "auto_artifact_salvage" => nameof(AllConfig.AutoArtifactSalvageConfig),
            "auto_genius_invokation" => nameof(AllConfig.AutoGeniusInvokationConfig),
            "auto_cook" => nameof(AllConfig.AutoCookConfig),
            _ => null
        };
        return propName is null ? null : JsonNamingPolicy.CamelCase.ConvertName(propName);
    }

    private static bool TryGetPropertyCaseInsensitive(JsonObject obj, string key, out string actualKey, out JsonNode? value)
    {
        if (obj.TryGetPropertyValue(key, out value))
        {
            actualKey = key;
            return true;
        }
        foreach (var kv in obj)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                actualKey = kv.Key;
                value = kv.Value;
                return true;
            }
        }
        actualKey = key;
        value = null;
        return false;
    }

    private static void MergeJsonObjectsCaseInsensitive(JsonObject target, JsonObject patch)
    {
        foreach (var kv in patch.ToList())
        {
            if (kv.Value is null) continue;
            if (TryGetPropertyCaseInsensitive(target, kv.Key, out var existingKey, out var existingVal))
            {
                if (existingVal is JsonObject existingObj && kv.Value is JsonObject patchObj)
                {
                    MergeJsonObjectsCaseInsensitive(existingObj, patchObj);
                }
                else
                {
                    target[existingKey] = kv.Value.DeepClone();
                }
            }
            else
            {
                target[kv.Key] = kv.Value.DeepClone();
            }
        }
    }

    private static void StripMaskedSecretsNode(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(kv => kv.Key).ToList())
            {
                var child = obj[key];
                if (child is JsonValue val && val.TryGetValue<string>(out var s) && s == "********" && IsSecretKey(key))
                {
                    obj.Remove(key);
                }
                else
                {
                    StripMaskedSecretsNode(child);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr) StripMaskedSecretsNode(item);
        }
    }

    private static void ApplyAllConfigProperties(AllConfig source, AllConfig destination)
    {
        foreach (var prop in typeof(AllConfig).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (!prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length > 0) continue;
            if (Attribute.IsDefined(prop, typeof(System.Text.Json.Serialization.JsonIgnoreAttribute))) continue;
            prop.SetValue(destination, prop.GetValue(source));
        }
    }

    private static void MaskSecretNodes(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(kv => kv.Key).ToList())
            {
                var child = obj[key];
                if (child is JsonValue val && val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) && IsSecretKey(key))
                {
                    obj[key] = "********";
                }
                else
                {
                    MaskSecretNodes(child);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr) MaskSecretNodes(item);
        }
    }

    private static void StripMaskedSecrets(JToken token)
    {
        if (token is JObject obj)
        {
            foreach (var prop in obj.Properties().ToList())
            {
                if (prop.Value.Type == JTokenType.String && prop.Value.Value<string>() == "********" && IsSecretKey(prop.Name))
                {
                    prop.Remove();
                }
                else
                {
                    StripMaskedSecrets(prop.Value);
                }
            }
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr) StripMaskedSecrets(item);
        }
    }

    private static bool IsSecretKey(string key)
    {
        var lower = key.ToLowerInvariant();
        return SecretKeyHints.Any(h => lower.Contains(h, StringComparison.Ordinal));
    }
}
