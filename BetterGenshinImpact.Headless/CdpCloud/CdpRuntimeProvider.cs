using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input.Backends.WebSdk;
using BetterGenshinImpact.Core.Mask;
using BetterGenshinImpact.GameTask.Model;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service.Interface;
using Fischless.GameCapture;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Headless.CdpCloud;

/// <summary>
/// 无头云原神 CDP 运行环境提供者：
/// 复用 BetterGI 的 <see cref="IGameRuntimeProvider"/>、<see cref="WebSdkInputBackend"/> 与 <see cref="GameRuntime"/> 契约。
/// </summary>
public sealed class CdpRuntimeProvider : IGameRuntimeProvider
{
    private readonly CdpBrowserSession _session;
    private readonly CloudGenshinLoginService _loginService;
    private readonly IMaskWindowDrawingBoard _maskDrawingBoard;
    private readonly IMaskWindowMapState _maskMapState;
    private readonly ILogger<CdpRuntimeProvider> _logger;
    private readonly string _dataDir;

    public CdpRuntimeProvider(
        CdpBrowserSession session,
        CloudGenshinLoginService loginService,
        IMaskWindowDrawingBoard maskDrawingBoard,
        IMaskWindowMapState maskMapState,
        ILogger<CdpRuntimeProvider> logger,
        string dataDir)
    {
        _session = session;
        _loginService = loginService;
        _maskDrawingBoard = maskDrawingBoard;
        _maskMapState = maskMapState;
        _logger = logger;
        _dataDir = dataDir;
    }

    public GameRuntimeKind Kind => GameRuntimeKind.WebPage;

    public async Task<GameRuntime?> AcquireAsync(CancellationToken ct)
    {
        await _session.EnsureStartedAsync(_dataDir, _session.ActiveAccountTag, navigateIfNeeded: true, ct)
            .ConfigureAwait(false);

        // 若已登录在大厅或排队中，自动推进进入游戏并等待 WebRTC 通道就绪
        if (!_session.IsGameReady)
        {
            _logger.LogInformation("等待云原神 WebRTC 数据通道就绪（如未登录请通过 HTTP API / Web 控制台扫码登录）...");
            var st = await _loginService.EnterGameAsync(_dataDir, _session.ActiveAccountTag, waitTimeoutSec: 180, ct)
                .ConfigureAwait(false);
            if (!_session.IsGameReady && st.GetValueOrDefault("state")?.ToString() == "login")
            {
                _logger.LogWarning("云原神处于未登录状态，无法启动自动化任务");
                return null;
            }
        }

        if (_session.Client is null || _session.InputBridge is null)
        {
            return null;
        }

        var window = new CdpGameWindow(() => _session.IsGameReady, CdpBrowserSession.TargetWidth, CdpBrowserSession.TargetHeight);
        IGameCapture? capture = null;
        try
        {
            var systemInfo = new SystemInfo(window.Viewport, _maskDrawingBoard);
            capture = new CdpGameCapture(_session.Client, _logger, CdpBrowserSession.TargetWidth, CdpBrowserSession.TargetHeight);
            capture.Start(window.Handle);
            var input = new WebSdkInputBackend(_session.InputBridge, () => window.Viewport.ScreenRect);
            return new GameRuntime(Kind, window, capture, input, systemInfo, _maskDrawingBoard, _maskMapState);
        }
        catch
        {
            capture?.Dispose();
            window.Dispose();
            throw;
        }
    }

    public void CloseGame(GameRuntime? current)
    {
        _ = _session.StopAsync(closeOwnedBrowser: !_session.IsSharedCdpMode);
    }
}
