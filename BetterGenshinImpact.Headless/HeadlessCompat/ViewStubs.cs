// Headless stubs & functional implementations for View / ViewModel / desktop-only modules referenced by core logic.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition.OCR.Paddle;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.Core.Recorder.Model;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.Service.Notification.Model;
using BetterGenshinImpact.Service.Notifier.Interface;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Vanara.PInvoke;

namespace System.Windows.Media
{
    public enum Stretch { None = 0, Fill = 1, Uniform = 2, UniformToFill = 3 }
}

namespace System.Windows.Interop
{
    public sealed class WindowInteropHelper
    {
        public WindowInteropHelper(System.Windows.Window? window) { }
        public nint Handle => nint.Zero;
    }
    public sealed class HwndSource
    {
        public nint Handle => nint.Zero;
        public static HwndSource? FromHwnd(nint hwnd) => null;
    }
}

namespace System.Windows.Resources
{
    public sealed class StreamResourceInfo
    {
        public Stream? Stream { get; set; }
    }
}

namespace System.Windows.Data
{
    public class Binding { }
}

namespace System.Windows.Controls.Primitives
{
    public class ToggleButton : System.Windows.Controls.Control { }
}

namespace Wpf.Ui.Controls
{
    public enum WindowBackdropType { None = 0, Auto = 1, Mica = 2, Acrylic = 3, Tabbed = 4 }
    public class TextBox : System.Windows.Controls.TextBox { }
}

namespace Windows.Networking.PushNotifications
{
    public sealed class PushNotificationChannel { }
}

namespace Vanara.PInvoke
{
    public static class DwmApi
    {
        public enum DWMWINDOWATTRIBUTE { DWMWA_EXTENDED_FRAME_BOUNDS = 9 }
        public static HRESULT DwmGetWindowAttribute(HWND hwnd, DWMWINDOWATTRIBUTE attr, out RECT rect)
        {
            rect = new RECT(0, 0, 1920, 1080);
            return HRESULT.S_OK;
        }
        public static HRESULT DwmGetWindowAttribute<T>(HWND hwnd, DWMWINDOWATTRIBUTE attr, out T value)
        {
            value = default!;
            return HRESULT.S_OK;
        }
    }
}

namespace OpenCvSharp.Extensions
{
    public static class BitmapConverter
    {
        public static System.Drawing.Bitmap ToBitmap(this OpenCvSharp.Mat mat) => new(mat);
        public static OpenCvSharp.Mat ToMat(this System.Drawing.Bitmap bmp) => bmp.BackingMat?.Clone() ?? new OpenCvSharp.Mat();
    }
}

namespace BetterGenshinImpact.Helpers
{
    public class DeviceIdHelper
    {
        public static string DeviceId => $"{Environment.MachineName}-headless";
    }
}

namespace BetterGenshinImpact.View.Controls.Cascading
{
    public interface ICascadingItem
    {
        string Label { get; }
        object? Value { get; }
        IReadOnlyList<ICascadingItem>? Children { get; }
    }
}

namespace BetterGenshinImpact.View.Controls
{
    public interface ICascadingItem
    {
        string Label { get; }
        object? Value { get; }
        IReadOnlyList<ICascadingItem>? Children { get; }
    }
}

namespace BetterGenshinImpact.View
{
    public class MainWindow : System.Windows.Window { }
    public class MaskWindow : System.Windows.Window
    {
        public static MaskWindow Instance => new();
        public void Refresh() { }
    }
    public class HtmlMaskWindow : System.Windows.Window
    {
        public static void Clear() { }
        public static void Hide() { }
        public static void CloseAll() { }
    }
}

namespace BetterGenshinImpact.View.Windows
{
    public class CloudWebHostWindow : System.Windows.Window { }

    public static class ThemedMessageBox
    {
        public static Task<System.Windows.MessageBoxResult> InformationAsync(string message, string title = "")
        {
            Serilog.Log.Information("[Dialog] {Title}: {Message}", title, message);
            return Task.FromResult(System.Windows.MessageBoxResult.OK);
        }
        public static Task<System.Windows.MessageBoxResult> WarningAsync(string message, string title = "")
        {
            Serilog.Log.Warning("[Dialog] {Title}: {Message}", title, message);
            return Task.FromResult(System.Windows.MessageBoxResult.OK);
        }
        public static Task<System.Windows.MessageBoxResult> ErrorAsync(string message, string title = "")
        {
            Serilog.Log.Error("[Dialog] {Title}: {Message}", title, message);
            return Task.FromResult(System.Windows.MessageBoxResult.OK);
        }
        public static Task<System.Windows.MessageBoxResult> QuestionAsync(string message, string title = "")
        {
            Serilog.Log.Information("[Dialog:Question] {Title}: {Message}", title, message);
            return Task.FromResult(System.Windows.MessageBoxResult.Yes);
        }
        public static void Information(string message, string title = "") => _ = InformationAsync(message, title);
        public static void Warning(string message, string title = "") => _ = WarningAsync(message, title);
        public static void Error(string message, string title = "") => _ = ErrorAsync(message, title);
    }

    public class PromptDialog : System.Windows.Window
    {
        public string ResponseText { get; set; } = string.Empty;
        public PromptDialog() { }
        public PromptDialog(string question, string title, object? content = null, string defaultValue = "")
        {
            ResponseText = defaultValue;
        }
        public static string Prompt(string question, string title = "", string defaultValue = "") => defaultValue;
    }
}

namespace BetterGenshinImpact.View.Pages.SoloTaskSettings
{
    public class AutoBossSettingsView : System.Windows.Controls.UserControl { }
    public class AutoDomainSettingsView : System.Windows.Controls.UserControl { }
    public class AutoLeyLineOutcropSettingsView : System.Windows.Controls.UserControl { }
    public class AutoStygianOnslaughtSettingsView : System.Windows.Controls.UserControl { }
    public class ClaimDailyRewardsSettingsView : System.Windows.Controls.UserControl { }
    public class CraftCondensedResinSettingsView : System.Windows.Controls.UserControl { }
    public class SereniteaPotSettingsView : System.Windows.Controls.UserControl { }
    public class ResinPlanSettingsView : System.Windows.Controls.UserControl { }
}

namespace BetterGenshinImpact.ViewModel.SoloTaskSettings
{
    public class AutoBossSettingsViewModel : ObservableObject { }
    public class AutoDomainSettingsViewModel : ObservableObject { }
    public class AutoLeyLineOutcropSettingsViewModel : ObservableObject { }
    public class AutoStygianOnslaughtSettingsViewModel : ObservableObject { }
    public class ClaimDailyRewardsSettingsViewModel : ObservableObject { }
    public class CraftCondensedResinSettingsViewModel : ObservableObject { }
    public class SereniteaPotSettingsViewModel : ObservableObject { }
    public class ResinPlanSettingsViewModel : ObservableObject { }
}

namespace BetterGenshinImpact.ViewModel.Pages.OneDragon
{
    public abstract class OneDragonBaseViewModel : ObservableObject
    {
        public virtual string Title => string.Empty;
    }
}

namespace BetterGenshinImpact.ViewModel.Pages
{
    public class HomePageViewModel : ObservableObject { }
    public class OneDragonFlowViewModel : ObservableObject { }

    public class MapPathingViewModel : ObservableObject
    {
        public static string PathJsonPath => Global.Absolute(@"User\AutoPathing");
    }

    public class ScriptControlViewModel : ObservableObject
    {
        public static List<ScriptGroupProject> GetNextProjects(ScriptGroup group)
        {
            if (group?.Projects is null) return new List<ScriptGroupProject>();
            return group.Projects.Where(p => p.Status == "Enabled").ToList();
        }
    }

    public class KeyBindingsSettingsPageViewModel : ObservableObject
    {
        public static User32.VK MappingKey(User32.VK vk) => vk;
    }

    public class TaskSettingsPageViewModel : ObservableObject
    {
        private readonly AllConfig _config;
        public TaskSettingsPageViewModel(IConfigService? configService = null)
        {
            _config = configService?.Get() ?? new AllConfig();
        }

        public int AutoWoodRoundNum => 10;
        public int AutoWoodDailyMaxCount => 2000;
        public bool SaveScreenshotOnKeyTick => false;

        /// <summary>返回 true 表示未找到策略（与原 ViewModel 语义保持一致）。</summary>
        public bool GetFightStrategy(out string path)
            => GetFightStrategy(_config.AutoFightConfig.StrategyName, out path);

        /// <summary>返回 true 表示未找到策略（与原 ViewModel 语义保持一致）。</summary>
        public bool GetFightStrategy(string strategyName, out string path)
        {
            if (string.IsNullOrWhiteSpace(strategyName))
            {
                path = string.Empty;
                return true;
            }
            if (strategyName == "根据队伍自动选择")
            {
                path = string.Empty;
                return false;
            }
            var candidate = Global.Absolute($@"User\AutoFight\{strategyName}.txt");
            if (File.Exists(candidate))
            {
                path = candidate;
                return false;
            }
            if (File.Exists(strategyName))
            {
                path = strategyName;
                return false;
            }
            path = candidate;
            return false;
        }

        public bool GetTcgStrategy(out string content)
        {
            var name = _config.AutoGeniusInvokationConfig.StrategyName;
            var candidate = Global.Absolute($@"User\AutoGeniusInvokation\{name}.txt");
            if (!string.IsNullOrWhiteSpace(name) && File.Exists(candidate))
            {
                content = File.ReadAllText(candidate);
                return true;
            }
            content = string.Empty;
            return false;
        }
    }
}

namespace BetterGenshinImpact.ViewModel.Windows
{
    public class AutoComboTreeWindowViewModel : ObservableObject { }

    public sealed class ESkillClassifyResult
    {
        public object? State { get; set; }
        public object? Code { get; set; }
        public string? AvatarName { get; set; }
        public System.Windows.Rect ClassifyRect { get; set; }
        public System.Windows.Point TextPosition { get; set; }
    }

    public sealed class ESkillClassifyViewModel : ObservableObject
    {
        public static ESkillClassifyViewModel Instance { get; } = new();
        public ESkillClassifyResult? Result { get; set; }
    }
}

namespace BetterGenshinImpact.ViewModel
{
    public class MainWindowViewModel : ObservableObject { }
}
