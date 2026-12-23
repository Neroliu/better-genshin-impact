using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Headless.CdpCloud;
using BetterGenshinImpact.Headless.NativeCloud;
using BetterGenshinImpact.Headless.Runtime;
using BetterGenshinImpact.Service.ExternalAccess;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Headless.Server;

/// <summary>
/// 注册全部对齐 OK-WW / OK-NTE / March7thAssistant / SRAServer / CloudGameManager 的 REST API、SSE 与 Web 控制台端点。
/// </summary>
public static class HeadlessApiEndpoints
{
    private static readonly JsonSerializerOptions SseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void MapAll(WebApplication app, HeadlessRuntime runtime, IBgiExternalCapabilityService capabilityService)
    {
        // 统一鉴权中间件（/api/health、/openapi.json、/ 与静态页放行）
        app.Use(async (ctx, next) =>
        {
            if (HttpMethods.IsOptions(ctx.Request.Method))
            {
                await next(ctx).ConfigureAwait(false);
                return;
            }

            var path = ctx.Request.Path.Value ?? "/";
            var isPublic = path.Equals("/api/health", StringComparison.OrdinalIgnoreCase)
                           || path.Equals("/openapi.json", StringComparison.OrdinalIgnoreCase)
                           || path.Equals("/", StringComparison.OrdinalIgnoreCase)
                           || path.StartsWith("/static/", StringComparison.OrdinalIgnoreCase)
                           || path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase);

            if (!isPublic && (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                              || path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase)
                              || path.StartsWith("/ws/", StringComparison.OrdinalIgnoreCase)))
            {
                var configuredToken = runtime.SettingsStore.GetConfiguredAccessToken();
                if (!HeadlessAuthHelper.IsAuthorized(ctx.Request, configuredToken))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    ctx.Response.Headers["WWW-Authenticate"] = "Bearer";
                    await ctx.Response.WriteAsJsonAsync(ApiEnvelope.Fail("未授权：访问令牌无效或缺失")).ConfigureAwait(false);
                    return;
                }
            }

            await next(ctx).ConfigureAwait(false);
        });

        // ── Web 控制台（与 CloudGameManager /ui/bgi/ 反代兼容）──
        app.MapGet("/", () =>
        {
            var indexPath = Path.Combine(AppContext.BaseDirectory, "static", "index.html");
            if (!File.Exists(indexPath))
            {
                return Results.Text("BetterGI Headless API is running. Web console static/index.html not found.", "text/plain");
            }
            return Results.File(indexPath, "text/html; charset=utf-8");
        });

        app.MapGet("/openapi.json", () => Results.Json(OpenApiDocument.Build()));

        // ── 健康检查与鉴权 ──
        app.MapGet("/api/health", () => Results.Json(ApiEnvelope.Ok(new
        {
            status = "healthy",
            product = "BetterGI.Headless",
            version = Global.Version ?? "0.68.0",
            browser_connected = runtime.BrowserSession.IsConnected,
            login_browser_connected = runtime.LoginBrowserSession.IsConnected,
            has_dedicated_login_browser = runtime.HasDedicatedLoginBrowser,
            transport_mode = NativeRuntimeProvider.ResolveTransportMode(),
            native_active = runtime.NativeRuntimeProvider?.HasActiveSession ?? false,
            game_ready = runtime.BrowserSession.IsGameReady || (runtime.NativeRuntimeProvider?.HasActiveSession ?? false),
            task_running = runtime.GetTaskStatus()["running"]
        })));

        app.MapPost("/api/auth", () => Results.Json(ApiEnvelope.Ok(new { authenticated = true }, "鉴权成功")));

        // 兼容 BetterGI 原生 /api/v1/* 端点
        app.MapGet("/api/v1/health", async (CancellationToken ct) =>
            Results.Ok(await capabilityService.GetHealthAsync(ct).ConfigureAwait(false)));
        app.MapGet("/api/v1/version", async (CancellationToken ct) =>
            Results.Ok(await capabilityService.GetVersionAsync(ct).ConfigureAwait(false)));

        app.MapGet("/api/app/system-info", async (CancellationToken ct) =>
        {
            var cloudStatus = await runtime.LoginService.GetStatusAsync(ct).ConfigureAwait(false);
            var loginCloudStatus = runtime.HasDedicatedLoginBrowser
                ? await runtime.DedicatedLoginService.GetStatusAsync(ct).ConfigureAwait(false)
                : cloudStatus;
            return Results.Json(ApiEnvelope.Ok(new
            {
                product = "BetterGI.Headless",
                version = Global.Version ?? "0.68.0",
                os = Environment.OSVersion.ToString(),
                dotnet = Environment.Version.ToString(),
                data_dir = runtime.DataDir,
                browser_mode = runtime.BrowserSession.IsSharedCdpMode ? "cdp" : "standalone",
                transport_mode = NativeRuntimeProvider.ResolveTransportMode(),
                native_sidecar_url = NativeRuntimeProvider.ResolveSidecarUrl() ?? string.Empty,
                native_active = runtime.NativeRuntimeProvider?.HasActiveSession ?? false,
                has_dedicated_login_browser = runtime.HasDedicatedLoginBrowser,
                login_cdp_url = runtime.LoginBrowserSession.ConfiguredCdpUrl ?? string.Empty,
                cloudgame = cloudStatus,
                login_cloudgame = loginCloudStatus,
                task = runtime.GetTaskStatus()
            }));
        });

        // ── 任务发现、配置与执行 ──
        app.MapGet("/api/tasks", () => Results.Json(ApiEnvelope.Ok(runtime.ListTasks())));

        app.MapGet("/api/plans", () => Results.Json(ApiEnvelope.Ok(new
        {
            plans = runtime.ListPuloniaPlans(),
            one_dragon_configs = runtime.ListOneDragonConfigNames()
        })));

        app.MapGet("/api/one-dragon/configs", () => Results.Json(ApiEnvelope.Ok(new
        {
            configs = runtime.ListOneDragonConfigNames()
        })));

        app.MapGet("/api/tasks/{taskId}/config", (string taskId) =>
        {
            try
            {
                return Results.Json(ApiEnvelope.Ok(runtime.GetTaskConfig(Uri.UnescapeDataString(taskId))));
            }
            catch (ArgumentException ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 400);
            }
        });

        app.MapPut("/api/tasks/{taskId}/config", async (string taskId, HttpRequest req) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var updated = runtime.UpdateTaskConfig(Uri.UnescapeDataString(taskId), body);
                return Results.Json(ApiEnvelope.Ok(updated, "任务配置已更新"));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 400);
            }
        });

        app.MapPost("/api/tasks/{taskId}/config/reset", (string taskId) =>
        {
            try
            {
                return Results.Json(ApiEnvelope.Ok(runtime.GetTaskConfig(Uri.UnescapeDataString(taskId)), "已返回当前任务配置"));
            }
            catch (ArgumentException ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 400);
            }
        });

        app.MapPost("/api/task/run", async (HttpRequest req) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var accountTag = body["account_tag"]?.GetValue<string>() ?? "default";
                var planId = body["plan_id"]?.GetValue<string>();
                var oneDragonConfig = body["one_dragon_config"]?.GetValue<string>();
                var exitBrowserAfter = body["exit_browser_after"]?.GetValue<bool>() ?? false;
                var notify = body["notify"]?.GetValue<bool>() ?? false;
                var tasks = new List<string>();
                if (body["tasks"] is JsonArray arr)
                {
                    foreach (var n in arr)
                    {
                        var s = n?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(s)) tasks.Add(s);
                    }
                }
                else if (body["task"]?.GetValue<string>() is { Length: > 0 } single)
                {
                    tasks.Add(single);
                }

                JObject? parameters = body["parameters"] is JsonObject pObj ? JObject.Parse(pObj.ToJsonString()) : null;
                var record = runtime.StartTasks(tasks, accountTag, planId, oneDragonConfig, parameters, exitBrowserAfter, notify);
                return Results.Json(ApiEnvelope.Ok(new
                {
                    run_id = record.RunId,
                    tasks = record.Tasks,
                    plan_id = record.PlanId,
                    account_tag = record.AccountTag,
                    status = runtime.GetTaskStatus()
                }, "任务已启动"));
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 409);
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 400);
            }
        });

        app.MapPost("/api/task/single", async (HttpRequest req) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var taskName = body["task"]?.GetValue<string>()
                               ?? (body["tasks"] as JsonArray)?.FirstOrDefault()?.GetValue<string>()
                               ?? "one_dragon";
                var accountTag = body["account_tag"]?.GetValue<string>() ?? "default";
                var oneDragonConfig = body["one_dragon_config"]?.GetValue<string>();
                var exitBrowserAfter = body["exit_browser_after"]?.GetValue<bool>() ?? false;
                var notify = body["notify"]?.GetValue<bool>() ?? false;
                JObject? parameters = body["parameters"] is JsonObject pObj ? JObject.Parse(pObj.ToJsonString()) : null;

                var record = runtime.StartTasks(new[] { taskName }, accountTag, null, oneDragonConfig, parameters, exitBrowserAfter, notify);
                return Results.Json(ApiEnvelope.Ok(new
                {
                    run_id = record.RunId,
                    task = record.Tasks.FirstOrDefault(),
                    account_tag = record.AccountTag,
                    status = runtime.GetTaskStatus()
                }, "单任务已启动"));
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 409);
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 400);
            }
        });

        app.MapPost("/api/task/stop", async () =>
        {
            await runtime.StopActiveTaskAsync().ConfigureAwait(false);
            return Results.Json(ApiEnvelope.Ok(runtime.GetTaskStatus(), "已发送停止信号"));
        });

        app.MapGet("/api/task/status", () => Results.Json(ApiEnvelope.Ok(runtime.GetTaskStatus())));

        app.MapGet("/api/runs", (int? limit) => Results.Json(ApiEnvelope.Ok(new
        {
            runs = runtime.ListRuns(limit ?? 20)
        })));

        app.MapGet("/api/runs/{runId}", (string runId) =>
        {
            var rec = runtime.GetRun(runId);
            return rec is null
                ? Results.Json(ApiEnvelope.Fail($"未找到运行记录: {runId}"), statusCode: 404)
                : Results.Json(ApiEnvelope.Ok(rec));
        });

        // ── 配置读写 ──
        app.MapGet("/api/configs", () => Results.Json(ApiEnvelope.Ok(new
        {
            configs = runtime.ListConfigNames()
        })));

        app.MapGet("/api/configs/{name}", (string name) =>
        {
            try
            {
                return Results.Json(ApiEnvelope.Ok(runtime.ReadConfig(Uri.UnescapeDataString(name), maskSecrets: true)));
            }
            catch (ArgumentException ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 400);
            }
            catch (FileNotFoundException ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 404);
            }
        });

        app.MapPut("/api/configs/{name}", async (string name, HttpRequest req) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var updated = runtime.WriteConfig(Uri.UnescapeDataString(name), body);
                return Results.Json(ApiEnvelope.Ok(updated, "配置已保存"));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 400);
            }
        });

        app.MapGet("/api/settings", () => Results.Json(ApiEnvelope.Ok(runtime.SettingsStore.GetSnapshot(maskSecrets: true))));

        app.MapPut("/api/settings", async (HttpRequest req) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                return Results.Json(ApiEnvelope.Ok(runtime.SettingsStore.Update(body), "设置已保存"));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 400);
            }
        });

        // ── 后端控制、截屏与实时日志 SSE ──
        app.MapPost("/api/backend/restart", async (HttpRequest req, CancellationToken ct) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var accountTag = body["account_tag"]?.GetValue<string>() ?? runtime.BrowserSession.ActiveAccountTag;
                await runtime.StopActiveTaskAsync().ConfigureAwait(false);
                runtime.LoginService.ClearCache();
                await runtime.BrowserSession.StopAsync(closeOwnedBrowser: !runtime.BrowserSession.IsSharedCdpMode, ct).ConfigureAwait(false);
                await runtime.BrowserSession.EnsureStartedAsync(runtime.DataDir, accountTag, navigateIfNeeded: true, ct).ConfigureAwait(false);
                return Results.Json(ApiEnvelope.Ok(await runtime.LoginService.GetStatusAsync(ct).ConfigureAwait(false), "浏览器会话已重启"));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 500);
            }
        });

        app.MapPost("/api/backend/stop", async (CancellationToken ct) =>
        {
            await runtime.StopActiveTaskAsync().ConfigureAwait(false);
            runtime.LoginService.ClearCache();
            if (runtime.NativeRuntimeProvider is not null)
            {
                await runtime.NativeRuntimeProvider.CloseActiveSessionAsync(ct).ConfigureAwait(false);
            }
            await runtime.BrowserSession.StopAsync(closeOwnedBrowser: !runtime.BrowserSession.IsSharedCdpMode, ct).ConfigureAwait(false);
            return Results.Json(ApiEnvelope.Ok(new { stopped = true }, "已停止任务并断开浏览器"));
        });

        app.MapGet("/api/backend/logs", (int? limit, string? level) => Results.Json(ApiEnvelope.Ok(new
        {
            logs = runtime.LogHub.GetRecent(Math.Clamp(limit ?? 200, 1, 2000), level)
        })));

        app.MapGet("/api/backend/logs/stream", async (HttpContext ctx, int? replay, CancellationToken ct) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";

            var replayCount = Math.Clamp(replay ?? 80, 0, 500);
            var (subId, reader) = runtime.LogHub.Subscribe();
            try
            {
                if (replayCount > 0)
                {
                    foreach (var entry in runtime.LogHub.GetRecent(replayCount))
                    {
                        await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(entry, SseJsonOptions)}\n\n", ct).ConfigureAwait(false);
                    }
                }
                await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);

                while (!ct.IsCancellationRequested)
                {
                    using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    heartbeatCts.CancelAfter(TimeSpan.FromSeconds(15));
                    bool hasData;
                    try
                    {
                        hasData = await reader.WaitToReadAsync(heartbeatCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await ctx.Response.WriteAsync(": keepalive\n\n", ct).ConfigureAwait(false);
                        await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                        continue;
                    }

                    if (!hasData) break;

                    while (reader.TryRead(out var entry))
                    {
                        await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(entry, SseJsonOptions)}\n\n", ct).ConfigureAwait(false);
                    }
                    await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                runtime.LogHub.Unsubscribe(subId);
            }
        });

        app.MapGet("/api/backend/screenshot", async (HttpContext ctx, string? format, int? quality, string? purpose, CancellationToken ct) =>
        {
            try
            {
                var fmt = string.Equals(format, "png", StringComparison.OrdinalIgnoreCase) ? "png" : "jpeg";
                var q = Math.Clamp(quality ?? 85, 10, 100);
                if (!string.Equals(purpose, "login", StringComparison.OrdinalIgnoreCase)
                    && runtime.NativeRuntimeProvider?.HasActiveSession == true)
                {
                    var nativeBytes = await runtime.NativeRuntimeProvider.CapturePreviewAsync(fmt, q, ct).ConfigureAwait(false);
                    if (nativeBytes is { Length: > 0 })
                    {
                        ctx.Response.Headers.CacheControl = "no-store";
                        return Results.File(nativeBytes, fmt == "png" ? "image/png" : "image/jpeg");
                    }
                }
                var session = string.Equals(purpose, "login", StringComparison.OrdinalIgnoreCase)
                    ? runtime.LoginBrowserSession
                    : runtime.BrowserSession;
                var bytes = await session.CaptureScreenshotBytesAsync(fmt, q, ct).ConfigureAwait(false);
                ctx.Response.Headers.CacheControl = "no-store";
                return Results.File(bytes, fmt == "png" ? "image/png" : "image/jpeg");
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 503);
            }
        });

        // ── 云原神生命周期与登录（对齐 SRA / M7A / OK-WW，支持双浏览器池 task/login 隔离）──
        app.MapGet("/api/cloudgame/status", async (string? purpose, CancellationToken ct) =>
        {
            var svc = string.Equals(purpose, "login", StringComparison.OrdinalIgnoreCase)
                ? runtime.DedicatedLoginService
                : runtime.LoginService;
            var status = await svc.GetStatusAsync(ct).ConfigureAwait(false);
            status["has_dedicated_login_browser"] = runtime.HasDedicatedLoginBrowser;
            status["login_cdp_url"] = runtime.LoginBrowserSession.ConfiguredCdpUrl ?? string.Empty;
            return Results.Json(ApiEnvelope.Ok(status));
        });

        app.MapPost("/api/cloudgame/start", async (HttpRequest req, CancellationToken ct) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var accountTag = body["account_tag"]?.GetValue<string>() ?? "default";
                var safeAccount = CdpBrowserSession.SanitizeAccountTag(accountTag);
                var purpose = NormalizeBrowserPurpose(body["purpose"]?.GetValue<string>(), defaultPurpose: "task");
                if (purpose == "login")
                {
                    if (NativeRuntimeProvider.IsNativeModeRequested() && runtime.NativeRuntimeProvider is not null)
                    {
                        var nativeSt = await runtime.NativeRuntimeProvider.NativeQrLogin
                            .OpenLoginAsync(runtime.DataDir, accountTag, ct).ConfigureAwait(false);
                        nativeSt["purpose"] = purpose;
                        return Results.Json(ApiEnvelope.Ok(nativeSt, "云原神原生协议登录已就绪"));
                    }
                    if (!string.Equals(runtime.LoginBrowserSession.ActiveAccountTag, safeAccount, StringComparison.Ordinal))
                    {
                        runtime.DedicatedLoginService.ClearCache();
                    }
                    await runtime.LoginBrowserSession.EnsureStartedAsync(runtime.DataDir, accountTag, navigateIfNeeded: true, ct).ConfigureAwait(false);
                    var st = await runtime.DedicatedLoginService.GetStatusAsync(ct).ConfigureAwait(false);
                    st["purpose"] = purpose;
                    return Results.Json(ApiEnvelope.Ok(st, "云原神登录浏览器已启动"));
                }

                if (!string.Equals(runtime.BrowserSession.ActiveAccountTag, safeAccount, StringComparison.Ordinal))
                {
                    runtime.LoginService.ClearCache();
                }
                await runtime.BrowserSession.EnsureStartedAsync(runtime.DataDir, accountTag, navigateIfNeeded: true, ct).ConfigureAwait(false);
                if (purpose == "all" && runtime.HasDedicatedLoginBrowser)
                {
                    if (!string.Equals(runtime.LoginBrowserSession.ActiveAccountTag, safeAccount, StringComparison.Ordinal))
                    {
                        runtime.DedicatedLoginService.ClearCache();
                    }
                    await runtime.LoginBrowserSession.EnsureStartedAsync(runtime.DataDir, accountTag, navigateIfNeeded: true, ct).ConfigureAwait(false);
                }
                var taskSt = await runtime.LoginService.GetStatusAsync(ct).ConfigureAwait(false);
                taskSt["purpose"] = purpose;
                return Results.Json(ApiEnvelope.Ok(taskSt, "云原神浏览器已启动"));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 503);
            }
        });

        app.MapPost("/api/cloudgame/stop", async (HttpRequest req, CancellationToken ct) =>
        {
            var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
            var purpose = NormalizeBrowserPurpose(body["purpose"]?.GetValue<string>(), defaultPurpose: "all");
            if (purpose == "login")
            {
                // 仅分离/停止登录浏览器，绝不干扰正在运行的任务浏览器 (:9222)
                runtime.NativeRuntimeProvider?.NativeQrLogin.Clear();
                runtime.DedicatedLoginService.ClearCache();
                await runtime.LoginBrowserSession.StopAsync(closeOwnedBrowser: !runtime.LoginBrowserSession.IsSharedCdpMode, ct).ConfigureAwait(false);
            }
            else if (purpose == "task")
            {
                runtime.LoginService.ClearCache();
                if (runtime.NativeRuntimeProvider is not null)
                {
                    await runtime.NativeRuntimeProvider.CloseActiveSessionAsync(ct).ConfigureAwait(false);
                }
                await runtime.BrowserSession.StopAsync(closeOwnedBrowser: !runtime.BrowserSession.IsSharedCdpMode, ct).ConfigureAwait(false);
            }
            else
            {
                runtime.LoginService.ClearCache();
                if (runtime.NativeRuntimeProvider is not null)
                {
                    await runtime.NativeRuntimeProvider.CloseActiveSessionAsync(ct).ConfigureAwait(false);
                }
                await runtime.BrowserSession.StopAsync(closeOwnedBrowser: !runtime.BrowserSession.IsSharedCdpMode, ct).ConfigureAwait(false);
                if (runtime.HasDedicatedLoginBrowser)
                {
                    runtime.DedicatedLoginService.ClearCache();
                    await runtime.LoginBrowserSession.StopAsync(closeOwnedBrowser: !runtime.LoginBrowserSession.IsSharedCdpMode, ct).ConfigureAwait(false);
                }
            }
            return Results.Json(ApiEnvelope.Ok(new
            {
                stopped = true,
                purpose,
                dedicated_login_browser = runtime.HasDedicatedLoginBrowser
            }, "云原神浏览器已停止/断开"));
        });

        app.MapPost("/api/cloudgame/reload", async (HttpRequest req, CancellationToken ct) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var purpose = NormalizeBrowserPurpose(body["purpose"]?.GetValue<string>(), defaultPurpose: "task");
                if (purpose == "login")
                {
                    await runtime.LoginBrowserSession.ReloadAsync(ct).ConfigureAwait(false);
                    return Results.Json(ApiEnvelope.Ok(await runtime.DedicatedLoginService.GetStatusAsync(ct).ConfigureAwait(false), "登录页面已刷新"));
                }
                await runtime.BrowserSession.ReloadAsync(ct).ConfigureAwait(false);
                return Results.Json(ApiEnvelope.Ok(await runtime.LoginService.GetStatusAsync(ct).ConfigureAwait(false), "页面已刷新"));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 503);
            }
        });

        app.MapPost("/api/cloudgame/enter", async (HttpRequest req, CancellationToken ct) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var accountTag = body["account_tag"]?.GetValue<string>() ?? "default";
                var timeout = body["timeout_sec"]?.GetValue<int>() ?? 120;
                var purpose = NormalizeBrowserPurpose(body["purpose"]?.GetValue<string>(), defaultPurpose: "task");
                var svc = purpose == "login" ? runtime.DedicatedLoginService : runtime.LoginService;
                var st = await svc.EnterGameAsync(runtime.DataDir, accountTag, timeout, ct).ConfigureAwait(false);
                if (st.GetValueOrDefault("exhausted") is true)
                {
                    return Results.Json(ApiEnvelope.Fail(CloudQuotaInfo.NoPlaytimeErrorMessage, st), statusCode: 400);
                }
                return Results.Json(ApiEnvelope.Ok(st, "已尝试进入云原神"));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 503);
            }
        });

        app.MapGet("/api/cloudgame/qrcode", async (HttpContext ctx, string? account_tag, CancellationToken ct) =>
        {
            try
            {
                if (NativeRuntimeProvider.IsNativeModeRequested() && runtime.NativeRuntimeProvider is not null)
                {
                    var (nativePng, _, already) = await runtime.NativeRuntimeProvider.NativeQrLogin
                        .StartQrCodeAsync(runtime.DataDir, account_tag ?? "default", forceRefresh: false, ct).ConfigureAwait(false);
                    if (already || nativePng.Length == 0)
                    {
                        return Results.Json(ApiEnvelope.Fail(already ? "账号已登录，无需扫码" : "未能获取到米游社登录二维码"), statusCode: 404);
                    }
                    ctx.Response.Headers.CacheControl = "no-store";
                    return Results.File(nativePng, "image/png");
                }
                var (png, _) = await runtime.DedicatedLoginService.CaptureQrCodeAsync(runtime.DataDir, account_tag ?? "default", true, ct).ConfigureAwait(false);
                if (png.Length == 0)
                {
                    return Results.Json(ApiEnvelope.Fail("未能获取到米游社登录二维码"), statusCode: 404);
                }
                ctx.Response.Headers.CacheControl = "no-store";
                return Results.File(png, "image/png");
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 503);
            }
        });

        app.MapGet("/api/cloudgame/login/status", async (CancellationToken ct) =>
        {
            if (NativeRuntimeProvider.IsNativeModeRequested()
                && runtime.NativeRuntimeProvider is not null
                && !runtime.LoginBrowserSession.IsConnected)
            {
                var nativeSt = await runtime.NativeRuntimeProvider.NativeQrLogin
                    .GetStatusAsync(runtime.DataDir, null, ct).ConfigureAwait(false);
                return Results.Json(ApiEnvelope.Ok(nativeSt));
            }
            return Results.Json(ApiEnvelope.Ok(await runtime.DedicatedLoginService.GetStatusAsync(ct).ConfigureAwait(false)));
        });

        app.MapPost("/api/cloudgame/login/open", async (HttpRequest req, CancellationToken ct) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var accountTag = body["account_tag"]?.GetValue<string>() ?? "default";
                if (NativeRuntimeProvider.IsNativeModeRequested() && runtime.NativeRuntimeProvider is not null)
                {
                    return Results.Json(ApiEnvelope.Ok(await runtime.NativeRuntimeProvider.NativeQrLogin
                        .OpenLoginAsync(runtime.DataDir, accountTag, ct).ConfigureAwait(false)));
                }
                return Results.Json(ApiEnvelope.Ok(await runtime.DedicatedLoginService.OpenLoginAsync(runtime.DataDir, accountTag, ct).ConfigureAwait(false)));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 503);
            }
        });

        app.MapPost("/api/cloudgame/login/qrcode/start", async (HttpRequest req, CancellationToken ct) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var accountTag = body["account_tag"]?.GetValue<string>() ?? "default";
                if (NativeRuntimeProvider.IsNativeModeRequested() && runtime.NativeRuntimeProvider is not null)
                {
                    var (nativePng, nativeQrUrl, alreadyLoggedIn) = await runtime.NativeRuntimeProvider.NativeQrLogin
                        .StartQrCodeAsync(runtime.DataDir, accountTag, forceRefresh: false, ct).ConfigureAwait(false);
                    if (alreadyLoggedIn)
                    {
                        return Results.Json(ApiEnvelope.Ok(new
                        {
                            logged_in = true,
                            has_qrcode = false,
                            qrcode_available = false,
                            qrcode_url = string.Empty,
                            image_size = 0,
                            native_qr = true
                        }, "账号已登录，无需扫码"));
                    }
                    return Results.Json(ApiEnvelope.Ok(new
                    {
                        logged_in = false,
                        has_qrcode = nativePng.Length > 0,
                        qrcode_available = nativePng.Length > 0,
                        qrcode_url = nativeQrUrl,
                        image_size = nativePng.Length,
                        native_qr = true
                    }, "已获取原生协议登录二维码"));
                }
                var (png, qrUrl) = await runtime.DedicatedLoginService.CaptureQrCodeAsync(runtime.DataDir, accountTag, true, ct).ConfigureAwait(false);
                if (png.Length == 0)
                {
                    var st = await runtime.DedicatedLoginService.GetStatusAsync(ct).ConfigureAwait(false);
                    if (st.GetValueOrDefault("logged_in") is true)
                    {
                        return Results.Json(ApiEnvelope.Ok(new
                        {
                            logged_in = true,
                            has_qrcode = false,
                            qrcode_available = false,
                            qrcode_url = string.Empty,
                            image_size = 0
                        }, "账号已登录，无需扫码"));
                    }
                    return Results.Json(ApiEnvelope.Fail("未能获取到登录二维码，请稍后重试", new
                    {
                        logged_in = false,
                        has_qrcode = false,
                        qrcode_available = false,
                        qrcode_url = string.Empty,
                        image_size = 0
                    }));
                }
                return Results.Json(ApiEnvelope.Ok(new
                {
                    logged_in = false,
                    has_qrcode = true,
                    qrcode_available = true,
                    qrcode_url = qrUrl,
                    image_size = png.Length
                }, "已获取登录二维码"));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 503);
            }
        });

        app.MapPost("/api/cloudgame/login/qrcode/refresh", async (HttpRequest req, CancellationToken ct) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var accountTag = body["account_tag"]?.GetValue<string>() ?? "default";
                if (NativeRuntimeProvider.IsNativeModeRequested() && runtime.NativeRuntimeProvider is not null)
                {
                    var (nativePng, nativeQrUrl, alreadyLoggedIn) = await runtime.NativeRuntimeProvider.NativeQrLogin
                        .StartQrCodeAsync(runtime.DataDir, accountTag, forceRefresh: true, ct).ConfigureAwait(false);
                    return Results.Json(ApiEnvelope.Ok(new
                    {
                        logged_in = alreadyLoggedIn,
                        has_qrcode = nativePng.Length > 0,
                        qrcode_available = nativePng.Length > 0,
                        qrcode_url = nativeQrUrl,
                        image_size = nativePng.Length,
                        native_qr = true
                    }, "原生协议二维码已刷新"));
                }
                var (png, qrUrl) = await runtime.DedicatedLoginService.CaptureQrCodeAsync(
                    runtime.DataDir,
                    accountTag,
                    forceSwitchTab: true,
                    ct,
                    refreshIfExpired: true).ConfigureAwait(false);
                if (png.Length == 0)
                {
                    var st = await runtime.DedicatedLoginService.GetStatusAsync(ct).ConfigureAwait(false);
                    if (st.GetValueOrDefault("logged_in") is true)
                    {
                        return Results.Json(ApiEnvelope.Ok(new
                        {
                            logged_in = true,
                            has_qrcode = false,
                            qrcode_available = false,
                            qrcode_url = string.Empty,
                            image_size = 0
                        }, "账号已登录，无需扫码"));
                    }
                    return Results.Json(ApiEnvelope.Fail("刷新登录二维码失败，请稍后重试", new
                    {
                        logged_in = false,
                        has_qrcode = false,
                        qrcode_available = false,
                        qrcode_url = string.Empty,
                        image_size = 0
                    }));
                }
                return Results.Json(ApiEnvelope.Ok(new
                {
                    logged_in = false,
                    has_qrcode = true,
                    qrcode_available = true,
                    qrcode_url = qrUrl,
                    image_size = png.Length
                }, "二维码已刷新"));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 503);
            }
        });

        app.MapGet("/api/cloudgame/login/qrcode/image", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (NativeRuntimeProvider.IsNativeModeRequested()
                && runtime.NativeRuntimeProvider is not null
                && !runtime.LoginBrowserSession.IsConnected)
            {
                var (nativePng, _) = runtime.NativeRuntimeProvider.NativeQrLogin.GetCachedQrCode();
                if (nativePng is null || nativePng.Length == 0)
                {
                    try
                    {
                        (nativePng, _, _) = await runtime.NativeRuntimeProvider.NativeQrLogin
                            .StartQrCodeAsync(runtime.DataDir, runtime.LoginBrowserSession.ActiveAccountTag, forceRefresh: false, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 503);
                    }
                }
                if (nativePng is null || nativePng.Length == 0)
                {
                    return Results.Json(ApiEnvelope.Fail("暂无可用登录二维码，请点击刷新二维码"), statusCode: 404);
                }
                ctx.Response.Headers.CacheControl = "no-store";
                return Results.File(nativePng, "image/png");
            }
            var (png, _) = runtime.DedicatedLoginService.GetCachedQrCode();
            if (png is null || png.Length == 0)
            {
                try
                {
                    (png, _) = await runtime.DedicatedLoginService.CaptureQrCodeAsync(runtime.DataDir, runtime.LoginBrowserSession.ActiveAccountTag, true, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 503);
                }
            }
            if (png is null || png.Length == 0)
            {
                return Results.Json(ApiEnvelope.Fail("暂无可用登录二维码，请点击刷新二维码"), statusCode: 404);
            }
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.File(png, "image/png");
        });

        app.MapGet("/api/cloudgame/login/captcha", async (CancellationToken ct) =>
        {
            var st = await runtime.DedicatedLoginService.GetStatusAsync(ct).ConfigureAwait(false);
            var active = st.TryGetValue("state", out var stateObj) && string.Equals(stateObj?.ToString(), "login", StringComparison.OrdinalIgnoreCase);
            return Results.Json(ApiEnvelope.Ok(new
            {
                active,
                has_image = runtime.DedicatedLoginService.HasCaptchaImage || runtime.LoginBrowserSession.IsConnected
            }));
        });

        app.MapGet("/api/cloudgame/login/captcha/image", async (HttpContext ctx, CancellationToken ct) =>
        {
            try
            {
                var png = await runtime.DedicatedLoginService.CaptureCaptchaImageAsync(ct).ConfigureAwait(false);
                ctx.Response.Headers.CacheControl = "no-store";
                return Results.File(png, "image/png");
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 503);
            }
        });

        app.MapPost("/api/cloudgame/login/captcha/interact", async (HttpRequest req, CancellationToken ct) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var action = body["action"]?.GetValue<string>() ?? "click";
                var x = body["x"]?.GetValue<double>() ?? 0;
                var y = body["y"]?.GetValue<double>() ?? 0;
                var ex = body["end_x"]?.GetValue<double>();
                var ey = body["end_y"]?.GetValue<double>();
                var st = await runtime.DedicatedLoginService.InteractAtPointAsync(action, x, y, ex, ey, ct).ConfigureAwait(false);
                return Results.Json(ApiEnvelope.Ok(st, "交互已执行"));
            }
            catch (Exception err)
            {
                return Results.Json(ApiEnvelope.Fail(err.Message), statusCode: 400);
            }
        });

        app.MapPost("/api/cloudgame/login/text", async (HttpRequest req, CancellationToken ct) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var text = body["text"]?.GetValue<string>() ?? string.Empty;
                await runtime.DedicatedLoginService.TypeTextIntoActiveElementAsync(text, ct).ConfigureAwait(false);
                return Results.Json(ApiEnvelope.Ok(new { typed = text.Length }, "文本已输入"));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 400);
            }
        });

        // ── 通知测试与远程操控 ──
        app.MapPost("/api/notify/test", async () =>
        {
            try
            {
                await runtime.SendTestNotificationAsync().ConfigureAwait(false);
                return Results.Json(ApiEnvelope.Ok(new { sent = true }, "测试通知已发送"));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 500);
            }
        });

        app.MapGet("/api/operator/list", () => Results.Json(ApiEnvelope.Ok(runtime.OperatorService.ListMethods())));

        app.MapGet("/api/operator/help/{method}", (string method) =>
        {
            var doc = runtime.OperatorService.GetHelp(method);
            return doc is null
                ? Results.Json(ApiEnvelope.Fail($"未知方法: {method}"), statusCode: 404)
                : Results.Json(ApiEnvelope.Ok(new { method, help = doc }));
        });

        app.MapPost("/api/operator/call", async (HttpRequest req, CancellationToken ct) =>
        {
            try
            {
                var body = await ReadJsonObjectAsync(req).ConfigureAwait(false);
                var method = body["method"]?.GetValue<string>() ?? string.Empty;
                var args = body["args"] as JsonObject ?? body;
                var res = await runtime.OperatorService.CallAsync(method, args, ct).ConfigureAwait(false);
                return Results.Json(ApiEnvelope.Ok(res));
            }
            catch (Exception ex)
            {
                return Results.Json(ApiEnvelope.Fail(ex.Message), statusCode: 400);
            }
        });
    }

    private static string NormalizeBrowserPurpose(string? raw, string defaultPurpose)
    {
        var p = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return p is "login" or "task" or "all" ? p : defaultPurpose;
    }

    private static async Task<JsonObject> ReadJsonObjectAsync(HttpRequest req)
    {
        if (req.ContentLength is 0) return new JsonObject();
        try
        {
            using var reader = new StreamReader(req.Body);
            var text = await reader.ReadToEndAsync().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }
}
