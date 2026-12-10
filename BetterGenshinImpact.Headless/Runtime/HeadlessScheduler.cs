using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Headless.Runtime;

/// <summary>
/// 可选内置每日定时调度器（当由 CloudGameManager 接管调度时通过 --no-scheduler 禁用）。
/// </summary>
public sealed class HeadlessScheduler : BackgroundService
{
    private readonly HeadlessSettingsStore _settings;
    private readonly Func<string, string, Task> _triggerTask;
    private readonly ILogger<HeadlessScheduler> _logger;
    private readonly bool _disabled;
    private string _lastRunDate = string.Empty;

    public HeadlessScheduler(
        HeadlessSettingsStore settings,
        Func<string, string, Task> triggerTask,
        ILogger<HeadlessScheduler> logger,
        bool disabled)
    {
        _settings = settings;
        _triggerTask = triggerTask;
        _logger = logger;
        _disabled = disabled;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_disabled)
        {
            _logger.LogInformation("内置定时调度器已禁用 (--no-scheduler)");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var (enabled, hour, minute, taskId, accountTag) = _settings.GetScheduleConfig();
                if (enabled)
                {
                    var now = DateTime.Now;
                    var today = now.ToString("yyyy-MM-dd");
                    if (_lastRunDate != today && now.Hour == hour && now.Minute == minute)
                    {
                        _lastRunDate = today;
                        _logger.LogInformation("内置定时调度触发任务: {Task} (account={Account})", taskId, accountTag);
                        await _triggerTask(taskId, accountTag).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "内置定时调度循环异常");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
