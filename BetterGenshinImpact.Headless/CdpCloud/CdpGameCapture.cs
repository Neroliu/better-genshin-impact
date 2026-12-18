using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Fischless.GameCapture;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Headless.CdpCloud;

/// <summary>
/// 基于 Chromium CDP（<c>Page.startScreencast</c> 实时流 + <c>Page.captureScreenshot</c> 按需兜底）的跨平台无头截图器。
/// 产出与 BetterGI 1920x1080 模板完全兼容的 BGR <see cref="Mat"/> 帧。
/// </summary>
public sealed class CdpGameCapture : IGameCapture
{
    private readonly CdpClient _cdp;
    private readonly ILogger _logger;
    private readonly int _targetWidth;
    private readonly int _targetHeight;
    private readonly IDisposable _screencastSubscription;
    private readonly object _frameLock = new();
    private Mat? _latestFrame;
    private long _latestFrameTicks;
    private volatile bool _isCapturing;
    private volatile bool _disposed;

    public CdpGameCapture(CdpClient cdp, ILogger logger, int targetWidth = 1920, int targetHeight = 1080)
    {
        _cdp = cdp;
        _logger = logger;
        _targetWidth = targetWidth;
        _targetHeight = targetHeight;
        _screencastSubscription = _cdp.OnEvent("Page.screencastFrame", OnScreencastFrame);
    }

    public bool IsCapturing => _isCapturing && !_disposed && _cdp.IsConnected;

    public void Start(nint hWnd, Dictionary<string, object>? settings = null)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(CdpGameCapture));
        _isCapturing = true;
        _ = StartScreencastAsync();
    }

    private async Task StartScreencastAsync()
    {
        try
        {
            await _cdp.SendAsync("Page.startScreencast", new
            {
                format = "jpeg",
                quality = 90,
                maxWidth = _targetWidth,
                maxHeight = _targetHeight,
                everyNthFrame = 1
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "启动 CDP Page.startScreencast 失败，将回退到按需 captureScreenshot");
        }
    }

    private void OnScreencastFrame(JsonObject evt)
    {
        if (!_isCapturing || _disposed) return;

        var sessionId = evt["sessionId"]?.GetValue<int>() ?? 0;
        var b64 = evt["data"]?.GetValue<string>();

        if (sessionId > 0)
        {
            _ = _cdp.SendAsync("Page.screencastFrameAck", new { sessionId }).ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
        }

        if (string.IsNullOrEmpty(b64)) return;

        try
        {
            var bytes = Convert.FromBase64String(b64);
            var decoded = Cv2.ImDecode(bytes, ImreadModes.Color);
            if (decoded.Empty())
            {
                decoded.Dispose();
                return;
            }

            if (decoded.Width != _targetWidth || decoded.Height != _targetHeight)
            {
                var resized = new Mat();
                Cv2.Resize(decoded, resized, new Size(_targetWidth, _targetHeight), interpolation: InterpolationFlags.Linear);
                decoded.Dispose();
                decoded = resized;
            }

            lock (_frameLock)
            {
                _latestFrame?.Dispose();
                _latestFrame = decoded;
                _latestFrameTicks = Environment.TickCount64;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "解码 CDP Screencast 帧失败");
        }
    }

    public GameCaptureFrame? Capture()
    {
        if (!IsCapturing) return null;

        // 优先直接返回 500ms 内的 Screencast 最新帧，避免每次识图都做一次同步 RPC
        lock (_frameLock)
        {
            if (_latestFrame is { IsDisposed: false } && !_latestFrame.Empty()
                && Environment.TickCount64 - _latestFrameTicks <= 500)
            {
                return new GameCaptureFrame(_latestFrame.Clone(), new RECT(0, 0, _targetWidth, _targetHeight));
            }
        }

        // Screencast 未推送新帧（静态画面或尚未就绪）时按需拉取一帧
        try
        {
            var mat = CaptureOnceAsync().GetAwaiter().GetResult();
            if (mat is null || mat.Empty())
            {
                mat?.Dispose();
                return null;
            }

            lock (_frameLock)
            {
                _latestFrame?.Dispose();
                _latestFrame = mat.Clone();
                _latestFrameTicks = Environment.TickCount64;
            }

            return new GameCaptureFrame(mat, new RECT(0, 0, _targetWidth, _targetHeight));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "CDP 按需截屏失败");
            lock (_frameLock)
            {
                if (_latestFrame is { IsDisposed: false } && !_latestFrame.Empty())
                {
                    return new GameCaptureFrame(_latestFrame.Clone(), new RECT(0, 0, _targetWidth, _targetHeight));
                }
            }
            return null;
        }
    }

    public async Task<Mat?> CaptureOnceAsync(CancellationToken ct = default)
    {
        if (!_cdp.IsConnected) return null;
        var res = await _cdp.SendAsync("Page.captureScreenshot", new
        {
            format = "jpeg",
            quality = 90,
            fromSurface = true
        }, ct, TimeSpan.FromSeconds(10)).ConfigureAwait(false);

        var b64 = res?["data"]?.GetValue<string>();
        if (string.IsNullOrEmpty(b64)) return null;

        var bytes = Convert.FromBase64String(b64);
        var mat = Cv2.ImDecode(bytes, ImreadModes.Color);
        if (mat.Empty())
        {
            mat.Dispose();
            return null;
        }

        if (mat.Width != _targetWidth || mat.Height != _targetHeight)
        {
            var resized = new Mat();
            Cv2.Resize(mat, resized, new Size(_targetWidth, _targetHeight), interpolation: InterpolationFlags.Linear);
            mat.Dispose();
            mat = resized;
        }

        return mat;
    }

    public void Stop()
    {
        if (!_isCapturing) return;
        _isCapturing = false;
        if (_cdp.IsConnected)
        {
            _ = _cdp.SendAsync("Page.stopScreencast").ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _screencastSubscription.Dispose();
        Stop();
        lock (_frameLock)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
        }
    }
}
