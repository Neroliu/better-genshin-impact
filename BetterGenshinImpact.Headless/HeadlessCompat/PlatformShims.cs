// Headless stubs for desktop/Windows-only services & config models excluded from Linux build.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition.OCR.Paddle;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.Core.Recorder.Model;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.Notification.Model;
using BetterGenshinImpact.Service.Notifier.Interface;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoCombo
{
    public sealed class ComboTreeSession : IDisposable
    {
        public void Dispose() { }
    }

    public static class AutoComboRuntime
    {
        public static ComboTreeSession? Session { get; set; }
    }
}

namespace BetterGenshinImpact.GameTask.AutoCombo.ComboBuild
{
    public partial class AutoComboBuildConfig : ObservableObject { }

    public static class AutoComboBuildTask
    {
        public static Task<List<Avatar>> EnsureMainUiAndRecognizeTeamAsync(
            GameRuntime runtime, AllConfig config, ILogger logger, CancellationToken ct)
            => Task.FromResult(new List<Avatar>());

        public static Task<ComboTreeSession?> BuildComboTreeAsync(
            List<Avatar> avatars, AutoComboBuildConfig config, ILogger logger, CancellationToken ct)
            => Task.FromResult<ComboTreeSession?>(null);
    }
}

namespace BetterGenshinImpact.GameTask.AutoCombo.ComboRun
{
    public static class AutoComboRuntime
    {
        public static ComboTreeSession? Session { get; set; }
    }

    public sealed class AutoComboRunTask : ISoloTask<AutoFightParam, NoData>
    {
        public AutoComboRunTask(GameRuntime runtime, AllConfig config, ComboTreeSession session) { }
        public Task<SoloTaskResult<NoData>> RunAsync(AutoFightParam param, CancellationToken ct)
            => Task.FromResult<SoloTaskResult<NoData>>(SoloTaskResult.Failed("auto_combo_unsupported", "无头模式暂不支持 LLM 连招行为树，请使用战斗策略文件。"));
    }
}

namespace BetterGenshinImpact.GameTask.AutoDomain.TrainingGuide
{
    public static class TrainingGuideDomainOptions
    {
        public const string FallbackPicker = "fallback";
        public const string MaterialOverflowPicker = "material_overflow";
        public const string FollowTrainingPlanOption = "跟随培养计划";
        public static string NormalizeDomainName(string? domainName, string? picker = null) => domainName?.Trim() ?? string.Empty;
        public static bool IsValid(string? domainName, string? picker = null) => !string.IsNullOrWhiteSpace(domainName);
    }
}

namespace BetterGenshinImpact.GameTask.QuickTeleport
{
    public sealed class QuickTeleportTrigger : ITaskTrigger
    {
        public QuickTeleportTrigger(object? a = null, object? b = null) { }
        public string Name => "快速传送";
        public bool IsEnabled { get; set; }
        public bool IsEnabledByConfig => false;
        public int Priority => 0;
        public bool IsExclusive => false;
        public void Init() { }
        public void OnCapture(CaptureContent content) { }
    }
}

namespace BetterGenshinImpact.GameTask.AutoMusicGame
{
    public partial class AutoMusicGameConfig : ObservableObject { }
}

namespace BetterGenshinImpact.GameTask.MapMask
{
    public enum MapPointApiProvider { KongyingTavern = 0, MihoyoMap = 1, HoYoLabMap = 2 }
    public partial class MapMaskConfig : ObservableObject
    {
        public bool Enabled { get; set; }
    }
    public sealed class MapMaskTrigger : ITaskTrigger
    {
        public MapMaskTrigger(object? a = null, object? b = null) { }
        public string Name => "地图遮罩";
        public bool IsEnabled { get; set; }
        public bool IsEnabledByConfig => false;
        public int Priority => 0;
        public bool IsExclusive => false;
        public void Init() { }
        public void OnCapture(CaptureContent content) { }
    }
}

namespace BetterGenshinImpact.GameTask.SkillCd
{
    public partial class SkillCdConfig : ObservableObject
    {
        public bool Enabled { get; set; }
    }
    public sealed class SkillCdTrigger : ITaskTrigger
    {
        public SkillCdTrigger(object? a = null, object? b = null) { }
        public string Name => "技能CD";
        public bool IsEnabled { get; set; }
        public bool IsEnabledByConfig => false;
        public int Priority => 0;
        public bool IsExclusive => false;
        public void Init() { }
        public void OnCapture(CaptureContent content) { }
    }
}

namespace BetterGenshinImpact.GameTask.AutoSkip
{
    public sealed class SynopsisDisplayer
    {
        public object? SynopsisStyle { get; set; }
        public SynopsisDisplayer(object? a = null, object? b = null, object? c = null) { }
        public void OffShow() { }
        public void UpdateShow(object? a = null, object? b = null) { }
        public void ResetDialogueShownFlag() { }
        public void ResetFailedCatchCount() { }
        public void SpeedUp() { }
        public void CatchDialogue(object? text = null) { }
        public void CatchResponse(object? text = null) { }
    }
}

namespace BetterGenshinImpact.GameTask.AutoSkip.Audio
{
    public sealed class DialogueOptionAudioWaiter : IDisposable
    {
        public bool IsWaiting => false;
        public DialogueOptionAudioWaiter(object? _ = null) { }
        public bool Start(object? a = null, object? b = null, object? c = null) => false;
        public bool Update(object? _ = null) => false;
        public void Cancel() { }
        public void ReleaseDetector() { }
        public void Dispose() { }
    }
}

namespace BetterGenshinImpact.GameTask.AutoPathing
{
    public static class PathRecorder
    {
        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
    }
}

namespace BetterGenshinImpact.Model
{
    [Serializable]
    public class SettingItem
    {
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public List<string>? Options { get; set; }
        public Dictionary<string, List<string>>? CascadeOptions { get; set; }
        public object? Default { get; set; }
        public List<System.Windows.UIElement> ToControl(dynamic context) => new();
    }
}

namespace BetterGenshinImpact.Core.Recognition.Ncnn
{
    public static class NcnnDeviceInfo
    {
        public static string TypeText(int typeCode) => "CPU";
    }

    public static class NcnnAvailability
    {
        public static bool IsAvailable => false;
        public static string? UnavailableReason => "Headless Linux build uses ONNX Runtime CPU.";
    }

    public static class NcnnStartup
    {
        public static string? Prepare(NcnnConfig config)
        {
            config.UseOcr = false;
            config.UseYolo = false;
            return null;
        }
    }

    internal static class NcnnOcrBackend
    {
        public static (IOcrDetector Det, IOcrRecognizer Rec) Create(
            ILogger logger, PaddleOcrService.PaddleOcrModelType modelType, NcnnBackendSettings settings)
            => throw new PlatformNotSupportedException("Headless Linux build uses ONNX Runtime CPU for OCR.");
    }

    internal static class NcnnYoloBackend
    {
        public static bool IsRegistered(BgiOnnxModel model) => false;
        public static IYoloPredictorBackend Create(BgiOnnxModel model, ILogger logger, NcnnBackendSettings settings)
            => throw new PlatformNotSupportedException("Headless Linux build uses ONNX Runtime CPU for YOLO.");
    }
}

namespace BetterGenshinImpact.Core.Recorder
{
    public static class KeyMouseRecorder
    {
        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
    }

    public static class KeyMouseMacroPlayer
    {
        public static Task PlayMacro(GameRuntime runtime, string macro, CancellationToken ct, bool withDelay = true)
            => Task.CompletedTask;
        public static Task PlayMacro(GameRuntime runtime, List<MacroEvent> macroEvents, CancellationToken ct)
            => Task.CompletedTask;
    }

    public sealed class KeyMouseRecordService { }
}

namespace BetterGenshinImpact.Core.Script
{
    public sealed class ScriptRepoUpdater
    {
        public static ScriptRepoUpdater Instance { get; } = new();
        public static string CenterRepoPath => Global.Absolute(@"User\JsScript");
        public static string ReposPath => Global.Absolute(@"User\Repo");
        public static string ScriptUpdateBackupPath => Global.Absolute(@"Data\ScriptUpdateBackup");
        public static readonly IReadOnlyDictionary<string, string> RepoChannels = new Dictionary<string, string>();
        public Task WaitForAutoUpdateAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}

namespace BetterGenshinImpact.Core.Script.Dependence
{
    public sealed class KeyMouseHook : IDisposable
    {
        public KeyMouseHook(object? _ = null) { }
        public void Dispose() { }
    }

    public sealed class HtmlMask : IDisposable
    {
        public HtmlMask(object? _ = null, object? _2 = null) { }
        public void Dispose() { }
    }
}

namespace BetterGenshinImpact.GameTask.Runtime.WebPage
{
    public sealed class WebPageGameWindow : IGameWindow
    {
        public nint Handle => nint.Zero;
        public int ProcessId => Environment.ProcessId;
        public GameViewport Viewport => new(new RECT(0, 0, 1920, 1080), 1.0f);
        public bool IsAlive => false;
        public bool IsForeground => false;
        public bool IsMinimized => false;
        public bool RequiresForeground => false;
        public void Activate() { }
        public event EventHandler? ViewportChanged;
        public void Dispose() { }
    }

    public sealed class WebPageRuntimeProvider : IGameRuntimeProvider
    {
        public GameRuntimeKind Kind => GameRuntimeKind.WebPage;
        public Func<Task>? StopCaptureBeforeCloseAsync { get; set; }
        public Task<GameRuntime?> AcquireAsync(CancellationToken ct) => Task.FromResult<GameRuntime?>(null);
        public void CloseGame(GameRuntime? current) { }
    }
}

namespace BetterGenshinImpact.GameTask.Runtime.Win32
{
    public class Win32GameWindow : IGameWindow
    {
        public nint Handle => nint.Zero;
        public int ProcessId => Environment.ProcessId;
        public string ProcessName => "CloudGenshin";
        public GameViewport Viewport => new(new RECT(0, 0, 1920, 1080), 1.0f);
        public virtual bool IsAlive => false;
        public bool IsForeground => false;
        public bool IsMinimized => false;
        public virtual bool RequiresForeground => false;
        public virtual void Activate() { }
        public event EventHandler? ViewportChanged;
        public virtual void Dispose() { }
    }

    public sealed class Win32RuntimeProvider : IGameRuntimeProvider
    {
        public GameRuntimeKind Kind => GameRuntimeKind.Win32Window;
        public Task<GameRuntime?> AcquireAsync(CancellationToken ct) => Task.FromResult<GameRuntime?>(null);
        public void CloseGame(GameRuntime? current) { }
    }
}

namespace Fischless.GameCapture.Graphics
{
    public sealed class GraphicsCapture : IGameCapture
    {
        public bool IsCapturing => false;
        public void Start(nint hWnd, Dictionary<string, object>? settings = null) { }
        public GameCaptureFrame? Capture() => null;
        public void Stop() { }
        public void Dispose() { }
    }
}

namespace BetterGenshinImpact.Pulonia.Services
{
    internal sealed class PuloniaWindowsCredentialVault : IPuloniaCredentialVault
    {
        public void Write(string target, string userName, string password) { }
        public void Delete(string target) { }
    }
}

namespace BetterGenshinImpact.Service.Notifier
{
    public sealed class WindowsUwpNotifier : INotifier
    {
        public WindowsUwpNotifier(object? _ = null) { }
        public string Name => "WindowsUwp";
        public Task SendAsync(BaseNotificationData content) => Task.CompletedTask;
    }
}

namespace BetterGenshinImpact.Service
{
    public sealed class WindowsNotificationSuppressionService : IDisposable
    {
        public IDisposable TrySuppressForSoloTask() => this;
        public void Dispose() { }
    }

    public sealed class OverlayMetricsService
    {
        public bool IsEnabled => false;
        public void SetGameWindow(IGameWindow? window) { }
        public void SetGameWindow(nint hwnd) { }
        public void RecordCaptureFrame(double ms = 0) { }
        public void RecordTick(double ms = 0) { }
        public void RecordTick(BetterGenshinImpact.Service.Model.OverlayMetric.DispatcherTickMetrics metrics) { }
        public void RecordSkippedTick() { }
    }

    public sealed class PictureInPictureService
    {
        public static bool IsOpen => false;
        public static bool IsManuallyClosed => true;
        public static void Update(OpenCvSharp.Mat? mat) { }
        public static void UpdateFrame(OpenCvSharp.Mat? mat) { }
        public static void Hide(bool resetManual = false) { }
        public static void Show() { }
        public static void Close() { }
    }
}

namespace BetterGenshinImpact.Service.Model.OverlayMetric
{
    public struct DispatcherTickMetrics
    {
        public bool IsEnabled => false;
        public void Begin() { }
        public void EndCapture() { }
        public void AddTriggerCost(long startTimestamp) { }
        public void EndProcessing() { }
        public void Publish(BetterGenshinImpact.Service.OverlayMetricsService? service) { }
    }
}

namespace BetterGenshinImpact.Service.Instance
{
    public sealed class InstanceBootstrap
    {
        public static InstanceBootstrap Current { get; } = new();
        public InstanceContext Context { get; }

        public InstanceBootstrap()
        {
            Context = new InstanceContext(
                instanceType: BetterGiInstanceType.WebView,
                rootPipeName: "BetterGI.headless",
                rootSessionId: 0,
                instanceName: "headless");
        }

        public static InstanceBootstrap Initialize(string[]? args = null) => Current;
    }

    public sealed class InstanceService
    {
        public InstanceContext Context => InstanceBootstrap.Current.Context;
    }
}

namespace BetterGenshinImpact.Core.Recognition.ONNX
{
    public interface IInferenceDeviceDiscovery
    {
        IReadOnlyList<InferenceDeviceInfo> GetDevices(InferenceDeviceType engine, string runtimeDirectory);
    }

    public enum PciAddressState { Confirmed, Absent, Unknown }

    public sealed record DirectMlAdapterCandidate(string ModelKey, PciAddressState PciAddress, InferenceDeviceInfo Device);

    /// <summary>无头 Linux 模式的推理设备探测：固定暴露 CPU 提供程序，跳过 DirectML/DXGI。</summary>
    public sealed class InferenceDeviceDiscovery : IInferenceDeviceDiscovery
    {
        public IReadOnlyList<InferenceDeviceInfo> GetDevices(InferenceDeviceType engine, string runtimeDirectory) => engine switch
        {
            InferenceDeviceType.Cpu => [ResolvedInferenceRuntime.CpuDevice],
            _ => Array.Empty<InferenceDeviceInfo>()
        };
    }
}
