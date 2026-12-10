// Headless cross-platform shims for WPF / WinForms / Wpf.Ui types referenced by BetterGI core files.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

namespace System.ComponentModel
{
    public static class PropertyChangedEventManager
    {
        public static void AddHandler(INotifyPropertyChanged source, EventHandler<PropertyChangedEventArgs> handler, string propertyName)
        {
            if (source is not null) source.PropertyChanged += (s, e) => handler(s, e);
        }
        public static void RemoveHandler(INotifyPropertyChanged source, EventHandler<PropertyChangedEventArgs> handler, string propertyName) { }
    }
}

namespace System.Windows
{
    public struct Point
    {
        public double X { get; set; }
        public double Y { get; set; }
        public Point(double x, double y) { X = x; Y = y; }
        public static bool operator ==(Point a, Point b) => a.X == b.X && a.Y == b.Y;
        public static bool operator !=(Point a, Point b) => !(a == b);
        public override bool Equals(object? obj) => obj is Point p && this == p;
        public override int GetHashCode() => HashCode.Combine(X, Y);
    }

    public struct Size
    {
        public double Width { get; set; }
        public double Height { get; set; }
        public Size(double width, double height) { Width = width; Height = height; }
        public bool IsEmpty => Width < 0;
        public static Size Empty { get; } = new(-1, -1);
    }

    public struct Rect
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public double Left => X;
        public double Top => Y;
        public double Right => X + Width;
        public double Bottom => Y + Height;
        public bool IsEmpty => Width <= 0 || Height <= 0;
        public static Rect Empty { get; } = new(0, 0, 0, 0);

        public Rect(double x, double y, double width, double height)
        {
            X = x; Y = y; Width = width; Height = height;
        }
        public Rect(Point location, Size size) : this(location.X, location.Y, size.Width, size.Height) { }
        public Rect(Point p1, Point p2)
            : this(Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y), Math.Abs(p2.X - p1.X), Math.Abs(p2.Y - p1.Y)) { }

        public bool Contains(Point point) => point.X >= Left && point.X <= Right && point.Y >= Top && point.Y <= Bottom;
        public bool Contains(double x, double y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
    }

    public struct Thickness
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Right { get; set; }
        public double Bottom { get; set; }
        public Thickness(double uniform) : this(uniform, uniform, uniform, uniform) { }
        public Thickness(double left, double top, double right, double bottom)
        {
            Left = left; Top = top; Right = right; Bottom = bottom;
        }
    }

    public enum Visibility { Visible, Hidden, Collapsed }
    public enum WindowState { Normal, Minimized, Maximized }
    public enum TextWrapping { WrapWithOverflow = 0, NoWrap = 1, Wrap = 2 }
    public enum MessageBoxResult { None = 0, OK = 1, Cancel = 2, Yes = 6, No = 7 }
    public enum MessageBoxButton { OK = 0, OKCancel = 1, YesNoCancel = 3, YesNo = 4 }
    public enum MessageBoxImage { None = 0, Error = 16, Hand = 16, Stop = 16, Question = 32, Exclamation = 48, Warning = 48, Information = 64, Asterisk = 64 }

    public class DependencyObject { }
    public class UIElement : DependencyObject { }
    public class FrameworkElement : UIElement
    {
        public Thickness Margin { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public double MaxHeight { get; set; }
    }

    public class FrameworkElementFactory
    {
        public FrameworkElementFactory(Type type) { }
    }

    public class DataTemplate
    {
        public FrameworkElementFactory? VisualTree { get; set; }
        public object? DataType { get; set; }
        public DataTemplate() { }
        public DataTemplate(object dataType) => DataType = dataType;
        public void Seal() { }
    }

    public class DataTemplateKey
    {
        public DataTemplateKey(object dataType) { }
    }

    public class Window : FrameworkElement
    {
        public WindowState WindowState { get; set; }
        public string Title { get; set; } = string.Empty;
        public bool? DialogResult { get; set; }
        public void Show() { }
        public bool? ShowDialog() => true;
        public void Hide() { }
        public void Close() { }
        public bool Activate() => true;
    }

    public class Application
    {
        public static Application Current { get; } = new();
        public System.Windows.Threading.Dispatcher Dispatcher { get; } = new();
        public Window? MainWindow { get; set; }
        public Dictionary<object, object?> Resources { get; } = new();
        public void Shutdown(int exitCode = 0) { }
    }

    public static class Clipboard
    {
        private static string _text = string.Empty;
        public static void SetText(string text) => _text = text ?? string.Empty;
        public static void SetDataObject(object data, bool copy = false) => _text = data?.ToString() ?? string.Empty;
        public static string GetText() => _text;
        public static bool ContainsText() => !string.IsNullOrEmpty(_text);
        public static void Clear() => _text = string.Empty;
    }

    public static class SystemParameters
    {
        public static double PrimaryScreenWidth => 1920;
        public static double PrimaryScreenHeight => 1080;
        public static double VirtualScreenWidth => 1920;
        public static double VirtualScreenHeight => 1080;
    }
}

namespace System.Windows.Threading
{
    public enum DispatcherPriority { Send = 10, Normal = 9, DataBind = 8, Render = 7, Loaded = 6, Input = 5, Background = 4, ContextIdle = 3, ApplicationIdle = 2, SystemIdle = 1, Inactive = 0 }

    public class DispatcherOperation
    {
        public Task Task { get; }
        public DispatcherOperation(Task task) => Task = task;
        public bool Abort() => false;
        public System.Runtime.CompilerServices.TaskAwaiter GetAwaiter() => Task.GetAwaiter();
    }

    public class DispatcherOperation<T>
    {
        public Task<T> Task { get; }
        public DispatcherOperation(Task<T> task) => Task = task;
        public bool Abort() => false;
        public System.Runtime.CompilerServices.TaskAwaiter<T> GetAwaiter() => Task.GetAwaiter();
    }

    public class Dispatcher
    {
        public bool HasShutdownStarted => false;
        public bool CheckAccess() => true;
        public void VerifyAccess() { }
        public void Invoke(Action callback, DispatcherPriority priority = DispatcherPriority.Normal) => callback();
        public void Invoke(Action callback, DispatcherPriority priority, CancellationToken ct) => callback();
        public T Invoke<T>(Func<T> callback, DispatcherPriority priority = DispatcherPriority.Normal) => callback();
        public T Invoke<T>(Func<T> callback, DispatcherPriority priority, CancellationToken ct, TimeSpan timeout) => callback();
        public object? Invoke(Delegate method, params object[] args) => method.DynamicInvoke(args);
        public object? Invoke(Delegate method, DispatcherPriority priority, params object[] args) => method.DynamicInvoke(args);

        public DispatcherOperation InvokeAsync(Action callback, DispatcherPriority priority = DispatcherPriority.Normal)
        {
            callback();
            return new DispatcherOperation(Task.CompletedTask);
        }
        public DispatcherOperation<T> InvokeAsync<T>(Func<T> callback, DispatcherPriority priority = DispatcherPriority.Normal)
            => new(Task.FromResult(callback()));
        public DispatcherOperation<T> InvokeAsync<T>(Func<T> callback, DispatcherPriority priority, CancellationToken ct)
            => new(Task.FromResult(callback()));

        public DispatcherOperation BeginInvoke(Action callback, DispatcherPriority priority = DispatcherPriority.Normal)
            => InvokeAsync(callback, priority);
        public DispatcherOperation BeginInvoke(Delegate method, params object[] args)
        {
            method.DynamicInvoke(args);
            return new DispatcherOperation(Task.CompletedTask);
        }
    }
}

namespace System.Windows.Media
{
    public struct Color : IEquatable<Color>
    {
        public byte A { get; set; }
        public byte R { get; set; }
        public byte G { get; set; }
        public byte B { get; set; }
        public static Color FromArgb(byte a, byte r, byte g, byte b) => new() { A = a, R = r, G = g, B = b };
        public static Color FromRgb(byte r, byte g, byte b) => new() { A = 255, R = r, G = g, B = b };
        public bool Equals(Color other) => A == other.A && R == other.R && G == other.G && B == other.B;
        public override bool Equals(object? obj) => obj is Color c && Equals(c);
        public override int GetHashCode() => HashCode.Combine(A, R, G, B);
        public static bool operator ==(Color a, Color b) => a.Equals(b);
        public static bool operator !=(Color a, Color b) => !a.Equals(b);
    }

    public static class Colors
    {
        public static Color Transparent => Color.FromArgb(0, 0, 0, 0);
        public static Color White => Color.FromRgb(255, 255, 255);
        public static Color Black => Color.FromRgb(0, 0, 0);
        public static Color Red => Color.FromRgb(255, 0, 0);
        public static Color Green => Color.FromRgb(0, 128, 0);
        public static Color Lime => Color.FromRgb(0, 255, 0);
        public static Color Yellow => Color.FromRgb(255, 255, 0);
        public static Color Blue => Color.FromRgb(0, 0, 255);
        public static Color Cyan => Color.FromRgb(0, 255, 255);
        public static Color Orange => Color.FromRgb(255, 165, 0);
        public static Color Gray => Color.FromRgb(128, 128, 128);
    }

    public static class ColorConverter
    {
        public static object ConvertFromString(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return Colors.Transparent;
            var s = value.Trim().TrimStart('#');
            if (s.Length == 6 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
                return Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            if (s.Length == 8 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var argb))
                return Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
            return Colors.White;
        }
    }

    public abstract class Brush
    {
        public bool IsFrozen => true;
        public void Freeze() { }
    }

    public sealed class SolidColorBrush : Brush
    {
        public Color Color { get; set; }
        public SolidColorBrush() { }
        public SolidColorBrush(Color color) => Color = color;
    }

    public static class Brushes
    {
        public static SolidColorBrush Transparent { get; } = new(Colors.Transparent);
        public static SolidColorBrush White { get; } = new(Colors.White);
        public static SolidColorBrush Black { get; } = new(Colors.Black);
        public static SolidColorBrush Red { get; } = new(Colors.Red);
        public static SolidColorBrush Green { get; } = new(Colors.Green);
        public static SolidColorBrush Yellow { get; } = new(Colors.Yellow);
        public static SolidColorBrush Blue { get; } = new(Colors.Blue);
        public static SolidColorBrush Gray { get; } = new(Colors.Gray);
    }

    public class Pen
    {
        public Brush? Brush { get; set; }
        public double Thickness { get; set; } = 1.0;
        public Pen() { }
        public Pen(Brush brush, double thickness) { Brush = brush; Thickness = thickness; }
        public void Freeze() { }
    }

    public class ImageSource { }
}

namespace System.Windows.Media.Imaging
{
    public class BitmapSource : System.Windows.Media.ImageSource { }
    public class BitmapImage : BitmapSource
    {
        public Uri? UriSource { get; set; }
        public void BeginInit() { }
        public void EndInit() { }
        public void Freeze() { }
    }
    public class WriteableBitmap : BitmapSource { }
}

namespace System.Windows.Controls
{
    public enum ScrollBarVisibility { Disabled = 0, Auto = 1, Hidden = 2, Visible = 3 }
    public class Control : System.Windows.FrameworkElement { }
    public class ContentControl : Control
    {
        public object? Content { get; set; }
    }
    public class UserControl : ContentControl { }
    public class Page : FrameworkElement { }
    public class StackPanel : FrameworkElement
    {
        public List<UIElement> Children { get; } = new();
    }
    public class TextBlock : FrameworkElement
    {
        public string Text { get; set; } = string.Empty;
        public TextWrapping TextWrapping { get; set; }
    }
    public class CheckBox : FrameworkElement { public bool? IsChecked { get; set; } }
    public class ComboBox : FrameworkElement { }
    public class TextBox : FrameworkElement
    {
        public string Text { get; set; } = string.Empty;
        public TextWrapping TextWrapping { get; set; }
        public ScrollBarVisibility VerticalScrollBarVisibility { get; set; }
    }
    public class ScrollViewer : ContentControl
    {
        public ScrollBarVisibility VerticalScrollBarVisibility { get; set; }
        public ScrollBarVisibility HorizontalScrollBarVisibility { get; set; }
    }
}

namespace System.Windows.Input
{
    public enum Key
    {
        None = 0, Cancel = 1, Back = 2, Tab = 3, Enter = 6, Return = 6, Pause = 7,
        Capital = 8, CapsLock = 8, Escape = 13, Space = 18,
        Prior = 19, PageUp = 19, Next = 20, PageDown = 20, End = 21, Home = 22,
        Left = 23, Up = 24, Right = 25, Down = 26, PrintScreen = 30, Insert = 31, Delete = 32,
        D0 = 34, D1 = 35, D2 = 36, D3 = 37, D4 = 38, D5 = 39, D6 = 40, D7 = 41, D8 = 42, D9 = 43,
        A = 44, B = 45, C = 46, D = 47, E = 48, F = 49, G = 50, H = 51, I = 52, J = 53,
        K = 54, L = 55, M = 56, N = 57, O = 58, P = 59, Q = 60, R = 61, S = 62, T = 63,
        U = 64, V = 65, W = 66, X = 67, Y = 68, Z = 69,
        LWin = 70, RWin = 71, Apps = 72,
        NumPad0 = 74, NumPad1 = 75, NumPad2 = 76, NumPad3 = 77, NumPad4 = 78,
        NumPad5 = 79, NumPad6 = 80, NumPad7 = 81, NumPad8 = 82, NumPad9 = 83,
        Multiply = 84, Add = 85, Separator = 86, Subtract = 87, Decimal = 88, Divide = 89,
        F1 = 90, F2 = 91, F3 = 92, F4 = 93, F5 = 94, F6 = 95, F7 = 96, F8 = 97, F9 = 98, F10 = 99, F11 = 100, F12 = 101,
        NumLock = 114, Scroll = 115,
        LeftShift = 116, RightShift = 117, LeftCtrl = 118, RightCtrl = 119, LeftAlt = 120, RightAlt = 121,
        Oem1 = 140, OemSemicolon = 140, OemPlus = 141, OemComma = 142, OemMinus = 143, OemPeriod = 144,
        Oem2 = 145, OemQuestion = 145, Oem3 = 146, OemTilde = 146,
        Oem4 = 149, OemOpenBrackets = 149, Oem5 = 150, OemPipe = 150,
        Oem6 = 151, OemCloseBrackets = 151, Oem7 = 152, OemQuotes = 152
    }

    [Flags]
    public enum ModifierKeys { None = 0, Alt = 1, Control = 2, Shift = 4, Windows = 8 }
    public enum MouseButton { Left, Middle, Right, XButton1, XButton2 }

    public static class KeyInterop
    {
        public static int VirtualKeyFromKey(Key key) => key switch
        {
            >= Key.A and <= Key.Z => 0x41 + (key - Key.A),
            >= Key.D0 and <= Key.D9 => 0x30 + (key - Key.D0),
            >= Key.F1 and <= Key.F12 => 0x70 + (key - Key.F1),
            Key.Escape => 0x1B,
            Key.Space => 0x20,
            Key.Enter => 0x0D,
            Key.Tab => 0x09,
            Key.Back => 0x08,
            Key.LeftShift => 0xA0,
            Key.RightShift => 0xA1,
            Key.LeftCtrl => 0xA2,
            Key.RightCtrl => 0xA3,
            Key.LeftAlt => 0xA4,
            Key.RightAlt => 0xA5,
            _ => 0
        };

        public static Key KeyFromVirtualKey(int vk) => vk switch
        {
            >= 0x41 and <= 0x5A => Key.A + (vk - 0x41),
            >= 0x30 and <= 0x39 => Key.D0 + (vk - 0x30),
            >= 0x70 and <= 0x7B => Key.F1 + (vk - 0x70),
            0x1B => Key.Escape,
            0x20 => Key.Space,
            0x0D => Key.Enter,
            0x09 => Key.Tab,
            0x08 => Key.Back,
            _ => Key.None
        };
    }
}

namespace System.Windows.Forms
{
    public enum Keys
    {
        None = 0, LButton = 1, RButton = 2, MButton = 4, XButton1 = 5, XButton2 = 6,
        Back = 8, Tab = 9, Return = 13, Enter = 13, ShiftKey = 16, ControlKey = 17, Menu = 18,
        Pause = 19, Capital = 20, CapsLock = 20, Escape = 27, Space = 32,
        PageUp = 33, Prior = 33, PageDown = 34, Next = 34, End = 35, Home = 36,
        Left = 37, Up = 38, Right = 39, Down = 40, Insert = 45, Delete = 46,
        D0 = 48, D1 = 49, D2 = 50, D3 = 51, D4 = 52, D5 = 53, D6 = 54, D7 = 55, D8 = 56, D9 = 57,
        A = 65, B = 66, C = 67, D = 68, E = 69, F = 70, G = 71, H = 72, I = 73, J = 74,
        K = 75, L = 76, M = 77, N = 78, O = 79, P = 80, Q = 81, R = 82, S = 83, T = 84,
        U = 85, V = 86, W = 87, X = 88, Y = 89, Z = 90,
        LWin = 91, RWin = 92,
        NumPad0 = 96, NumPad1 = 97, NumPad2 = 98, NumPad3 = 99, NumPad4 = 100,
        NumPad5 = 101, NumPad6 = 102, NumPad7 = 103, NumPad8 = 104, NumPad9 = 105,
        F1 = 112, F2 = 113, F3 = 114, F4 = 115, F5 = 116, F6 = 117,
        F7 = 118, F8 = 119, F9 = 120, F10 = 121, F11 = 122, F12 = 123,
        LShiftKey = 160, RShiftKey = 161, LControlKey = 162, RControlKey = 163, LMenu = 164, RMenu = 165,
        OemSemicolon = 186, Oemplus = 187, Oemcomma = 188, OemMinus = 189, OemPeriod = 190,
        OemQuestion = 191, Oemtilde = 192, OemOpenBrackets = 219, OemPipe = 220, OemCloseBrackets = 221, OemQuotes = 222
    }

    public sealed class Screen
    {
        public static Screen PrimaryScreen { get; } = new();
        public System.Drawing.Rectangle Bounds { get; } = new(0, 0, 1920, 1080);
        public System.Drawing.Rectangle WorkingArea { get; } = new(0, 0, 1920, 1080);
        public static Screen[] AllScreens => [PrimaryScreen];
        public static Screen FromHandle(nint handle) => PrimaryScreen;
    }

    public static class Clipboard
    {
        public static void SetText(string text) => System.Windows.Clipboard.SetText(text);
        public static void SetDataObject(object data, bool copy = false) => System.Windows.Clipboard.SetDataObject(data, copy);
        public static string GetText() => System.Windows.Clipboard.GetText();
        public static void Clear() => System.Windows.Clipboard.Clear();
    }

    public enum MouseButtons { None = 0, Left = 0x100000, Right = 0x200000, Middle = 0x400000, XButton1 = 0x800000, XButton2 = 0x1000000 }
}

namespace Wpf.Ui.Controls
{
    public enum ControlAppearance { Primary, Secondary, Info, Transparent, Caution, Danger, Success, Dark, Light }
    public enum SymbolRegular { Empty = 0 }
    public enum MessageBoxResult { None, Primary, Secondary }

    public class MessageBox
    {
        public string Title { get; set; } = string.Empty;
        public object? Content { get; set; }
        public string PrimaryButtonText { get; set; } = string.Empty;
        public string CloseButtonText { get; set; } = string.Empty;
        public object? Owner { get; set; }
        public Task<MessageBoxResult> ShowDialogAsync() => Task.FromResult(MessageBoxResult.Primary);
    }
}

namespace Wpf.Ui.Violeta.Controls
{
    public static class Toast
    {
        public static void Information(string message, object? icon = null) => Serilog.Log.Information("[Toast] {Message}", message);
        public static void Success(string message, object? icon = null) => Serilog.Log.Information("[Toast:Success] {Message}", message);
        public static void Warning(string message, object? icon = null) => Serilog.Log.Warning("[Toast:Warning] {Message}", message);
        public static void Error(string message, object? icon = null) => Serilog.Log.Error("[Toast:Error] {Message}", message);
    }

    public static class MessageBox
    {
        public static System.Windows.MessageBoxResult Show(string text, string caption = "",
            System.Windows.MessageBoxButton button = System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage icon = System.Windows.MessageBoxImage.None)
        {
            Serilog.Log.Information("[MessageBox] {Caption}: {Text}", caption, text);
            return System.Windows.MessageBoxResult.OK;
        }
        public static System.Windows.MessageBoxResult Information(string text, string caption = "") => Show(text, caption);
        public static System.Windows.MessageBoxResult Warning(string text, string caption = "") => Show(text, caption);
        public static System.Windows.MessageBoxResult Error(string text, string caption = "") => Show(text, caption);
        public static System.Windows.MessageBoxResult Question(string text, string caption = "") => System.Windows.MessageBoxResult.Yes;
    }
}
