using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterGenshinImpact;

/// <summary>
/// 无头模式下的 App 静态服务定位器桥接，零侵入兼容原代码中的 App.GetService / App.GetLogger 调用。
/// </summary>
public partial class App : System.Windows.Application
{
    private static volatile IServiceProvider? _applicationServices;

    public static void InitializeServices(IServiceProvider services)
    {
        _applicationServices = services ?? throw new ArgumentNullException(nameof(services));
    }

    public static IServiceProvider ServiceProvider => _applicationServices
        ?? throw new InvalidOperationException("BetterGI Headless 宿主尚未初始化。");

    public static ILogger<T> GetLogger<T>()
    {
        return _applicationServices?.GetService<ILogger<T>>() ?? NullLogger<T>.Instance;
    }

    public static T? GetService<T>() where T : class
    {
        return _applicationServices?.GetService<T>();
    }

    public static object? GetService(Type type)
    {
        return _applicationServices?.GetService(type);
    }
}
