using System;
using BetterGenshinImpact.GameTask.Runtime;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Headless.CdpCloud;

/// <summary>
/// 无头云原神 CDP 虚拟窗口：固定 1920x1080 物理视口，不依赖桌面焦点，存活状态绑定到 WebRTC 就绪状态。
/// </summary>
public sealed class CdpGameWindow : IGameWindow
{
    private readonly Func<bool> _isAliveProbe;

    public CdpGameWindow(Func<bool> isAliveProbe, int width = 1920, int height = 1080)
    {
        _isAliveProbe = isAliveProbe;
        Viewport = new GameViewport(new RECT(0, 0, width, height), 1.0f);
    }

    public nint Handle => new(1);

    public int ProcessId => Environment.ProcessId;

    public GameViewport Viewport { get; }

    public bool IsAlive => _isAliveProbe();

    public bool IsForeground => true;

    public bool IsMinimized => false;

    public bool RequiresForeground => false;

    public void Activate() { }

    public event EventHandler? ViewportChanged;

    public void Dispose() { }
}
