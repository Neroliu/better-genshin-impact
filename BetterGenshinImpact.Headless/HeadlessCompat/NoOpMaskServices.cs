using System;
using System.Collections.Generic;
using System.Windows;
using BetterGenshinImpact.Core.Mask;

namespace BetterGenshinImpact.HeadlessCompat;

/// <summary>无头模式遮罩绘制板空实现。</summary>
public sealed class NoOpMaskWindowDrawingBoard : IMaskWindowDrawingBoard
{
    public void Set(MaskWindowDrawingGroup group, IReadOnlyList<MaskWindowDrawingShape>? shapes) { }
    public void Clear(MaskWindowDrawingGroup group) { }
    public void ClearAll() { }
}

/// <summary>无头模式遮罩宿主空实现。</summary>
public sealed class NoOpMaskWindowHost : IMaskWindowHost
{
    public void Attach(nint gameHandle) { }
    public void Detach() { }
    public void Close() { }
    public void ReportGameWindow(GameWindowState state) { }
    public MaskWindowState State => new(false, Rect.Empty);
    public event EventHandler<MaskWindowState>? StateChanged;
}

/// <summary>无头模式遮罩地图状态空实现。</summary>
public sealed class NoOpMaskWindowMapState : IMaskWindowMapState
{
    public void Update(bool? isInBigMap = null, Rect? bigMapViewport = null, Rect? miniMapViewport = null) { }
    public void Reset() { }
}
