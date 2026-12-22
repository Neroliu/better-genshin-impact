using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Fischless.GameCapture;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Headless.NativeCloud;

/// <summary>
/// 原生协议模式截屏器：直接从 <see cref="NativeSidecarClient"/> 拉取零重编码 BGR24 原始帧，
/// 产出与 BetterGI 1920x1080 模板完全兼容的 <see cref="MatType.CV_8UC3"/> <see cref="Mat"/>。
/// </summary>
public sealed class NativeGameCapture : IGameCapture
{
    private readonly NativeSidecarClient _sidecar;
    private readonly string _sessionId;
    private readonly ILogger _logger;
    private readonly int _targetWidth;
    private readonly int _targetHeight;
    private readonly object _frameLock = new();

    private Mat? _latestFrame;
    private long _latestFrameTicks;
    private long _lastSeq;
    private CancellationTokenSource? _pullCts;
    private Task? _pullTask;
    private volatile bool _isCapturing;
    private volatile bool _disposed;

    public NativeGameCapture(
        NativeSidecarClient sidecar,
        string sessionId,
        ILogger logger,
        int targetWidth = 1920,
        int targetHeight = 1080)
    {
        _sidecar = sidecar ?? throw new ArgumentNullException(nameof(sidecar));
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        _sessionId = sessionId;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _targetWidth = targetWidth > 0 ? targetWidth : 1920;
        _targetHeight = targetHeight > 0 ? targetHeight : 1080;
    }

    public bool IsCapturing => _isCapturing && !_disposed;

    public long LastFrameSeq => Interlocked.Read(ref _lastSeq);

    public void Start(nint hWnd, Dictionary<string, object>? settings = null)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeGameCapture));
        if (_isCapturing) return;

        _isCapturing = true;
        _pullCts = new CancellationTokenSource();
        var ct = _pullCts.Token;
        _pullTask = Task.Run(() => PullLoopAsync(ct), ct);
    }

    private async Task PullLoopAsync(CancellationToken ct)
    {
        var consecutiveErrors = 0;
        while (!ct.IsCancellationRequested && _isCapturing && !_disposed)
        {
            try
            {
                var seq = Interlocked.Read(ref _lastSeq);
                var frame = await _sidecar.GetFrameBgrAsync(_sessionId, waitSeq: seq, timeoutMs: 2000, ct)
                    .ConfigureAwait(false);
                if (frame is null)
                {
                    consecutiveErrors = 0;
                    continue;
                }

                var mat = DecodeBgrBytesToMat(frame.Data, frame.Width, frame.Height, _targetWidth, _targetHeight);
                if (mat is null)
                {
                    continue;
                }

                consecutiveErrors = 0;
                Interlocked.Exchange(ref _lastSeq, frame.Seq);
                lock (_frameLock)
                {
                    _latestFrame?.Dispose();
                    _latestFrame = mat;
                    _latestFrameTicks = Environment.TickCount64;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveErrors++;
                if (consecutiveErrors == 1 || consecutiveErrors % 10 == 0)
                {
                    _logger.LogDebug(ex, "cgm-webrtc 后台拉取 BGR24 帧失败 (session={SessionId}, errors={Count})",
                        _sessionId, consecutiveErrors);
                }
                try
                {
                    await Task.Delay(Math.Min(1000, 100 * consecutiveErrors), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    public static Mat? DecodeBgrBytesToMat(
        byte[] bgrBytes,
        int width,
        int height,
        int targetWidth = 1920,
        int targetHeight = 1080)
    {
        if (bgrBytes is null || width <= 0 || height <= 0) return null;
        var expectedLen = checked(width * height * 3);
        if (bgrBytes.Length < expectedLen) return null;

        var mat = new Mat(height, width, MatType.CV_8UC3);
        try
        {
            Marshal.Copy(bgrBytes, 0, mat.Data, expectedLen);
            if (width != targetWidth || height != targetHeight)
            {
                var resized = new Mat();
                Cv2.Resize(mat, resized, new Size(targetWidth, targetHeight), interpolation: InterpolationFlags.Linear);
                mat.Dispose();
                return resized;
            }
            return mat;
        }
        catch
        {
            mat.Dispose();
            throw;
        }
    }

    public GameCaptureFrame? Capture()
    {
        if (!IsCapturing) return null;

        lock (_frameLock)
        {
            if (_latestFrame is { IsDisposed: false } && !_latestFrame.Empty()
                && Environment.TickCount64 - _latestFrameTicks <= 500)
            {
                return new GameCaptureFrame(_latestFrame.Clone(), new RECT(0, 0, _targetWidth, _targetHeight));
            }
        }

        // 后台缓存为空或超时时按需拉取一帧
        try
        {
            var frame = _sidecar.GetFrameBgrAsync(_sessionId, waitSeq: 0, timeoutMs: 2000, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            if (frame is not null)
            {
                var mat = DecodeBgrBytesToMat(frame.Data, frame.Width, frame.Height, _targetWidth, _targetHeight);
                if (mat is not null && !mat.Empty())
                {
                    Interlocked.Exchange(ref _lastSeq, frame.Seq);
                    lock (_frameLock)
                    {
                        _latestFrame?.Dispose();
                        _latestFrame = mat.Clone();
                        _latestFrameTicks = Environment.TickCount64;
                    }
                    return new GameCaptureFrame(mat, new RECT(0, 0, _targetWidth, _targetHeight));
                }
                mat?.Dispose();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "cgm-webrtc 按需拉取 BGR24 帧失败 (session={SessionId})", _sessionId);
        }

        lock (_frameLock)
        {
            if (_latestFrame is { IsDisposed: false } && !_latestFrame.Empty())
            {
                return new GameCaptureFrame(_latestFrame.Clone(), new RECT(0, 0, _targetWidth, _targetHeight));
            }
        }

        return null;
    }

    public void Stop()
    {
        if (!_isCapturing) return;
        _isCapturing = false;
        try { _pullCts?.Cancel(); } catch { }
        try { _pullTask?.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _pullCts?.Dispose();
        _pullCts = null;
        _pullTask = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        lock (_frameLock)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
        }
    }
}
