using System.Collections.Generic;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.Headless.Server;

public static class OpenApiDocument
{
    public static Dictionary<string, object> Build() => new()
    {
        ["openapi"] = "3.0.3",
        ["info"] = new Dictionary<string, object>
        {
            ["title"] = "BetterGI Headless Cloud API",
            ["version"] = Global.Version ?? "0.68.0",
            ["description"] = "External HTTP API & Web Console for BetterGenshinImpact Headless Cloud Gaming (aligned with OK-WW, OK-NTE, March7thAssistant, SRAServer, and CloudGameManager)."
        },
        ["paths"] = new Dictionary<string, object>
        {
            ["/api/health"] = new { get = new { summary = "Health check (unauthenticated)" } },
            ["/api/auth"] = new { post = new { summary = "Verify access token" } },
            ["/api/app/system-info"] = new { get = new { summary = "System, BetterGI, cloud game, and task status" } },
            ["/api/v1/health"] = new { get = new { summary = "BetterGI native v1 health check" } },
            ["/api/v1/version"] = new { get = new { summary = "BetterGI native v1 version" } },
            ["/api/tasks"] = new { get = new { summary = "List all registered BetterGI SoloTasks, OneDragon configs, and Pulonia plans" } },
            ["/api/plans"] = new { get = new { summary = "List saved Pulonia task plans and OneDragon presets" } },
            ["/api/tasks/{task_id}/config"] = new
            {
                get = new { summary = "Read task parameter schema & current config" },
                put = new { summary = "Update task config parameters" }
            },
            ["/api/tasks/{task_id}/config/reset"] = new { post = new { summary = "Reset task config to defaults" } },
            ["/api/configs"] = new { get = new { summary = "List BetterGI User configs (config.json, OneDragon, Pulonia)" } },
            ["/api/configs/{name}"] = new
            {
                get = new { summary = "Read config JSON (secrets masked)" },
                put = new { summary = "Update config JSON atomically" }
            },
            ["/api/task/run"] = new { post = new { summary = "Run one or more BetterGI tasks / OneDragon / Pulonia plan asynchronously" } },
            ["/api/task/single"] = new { post = new { summary = "Run a single BetterGI task (by snake_case ID or Chinese display name)" } },
            ["/api/task/stop"] = new { post = new { summary = "Stop running task cooperatively and release inputs" } },
            ["/api/task/status"] = new { get = new { summary = "Get active/last task status" } },
            ["/api/runs"] = new { get = new { summary = "List recent task run records" } },
            ["/api/runs/{run_id}"] = new { get = new { summary = "Get run details" } },
            ["/api/backend/restart"] = new { post = new { summary = "Restart Cloud Genshin CDP browser session" } },
            ["/api/backend/stop"] = new { post = new { summary = "Stop active task and detach/close browser" } },
            ["/api/backend/logs"] = new { get = new { summary = "Fetch recent server & BetterGI logs" } },
            ["/api/backend/logs/stream"] = new { get = new { summary = "SSE real-time log stream" } },
            ["/api/backend/screenshot"] = new { get = new { summary = "Capture current Cloud Genshin screen (JPEG/PNG)" } },
            ["/api/cloudgame/status"] = new { get = new { summary = "Cloud Genshin state, WebRTC readiness & playtime" } },
            ["/api/cloudgame/start"] = new { post = new { summary = "Connect or launch headless Chromium on ys.mihoyo.com/cloud" } },
            ["/api/cloudgame/stop"] = new { post = new { summary = "Detach or stop headless Chromium" } },
            ["/api/cloudgame/enter"] = new { post = new { summary = "Click enter game and poll queue until ready" } },
            ["/api/cloudgame/reload"] = new { post = new { summary = "Reload Cloud Genshin page" } },
            ["/api/cloudgame/qrcode"] = new { get = new { summary = "Fetch miHoYo QR login PNG (SRA/M7A aligned)" } },
            ["/api/cloudgame/login/status"] = new { get = new { summary = "Get cloud login stage, QR & captcha status" } },
            ["/api/cloudgame/login/open"] = new { post = new { summary = "Open Cloud Genshin login dialog" } },
            ["/api/cloudgame/login/qrcode/start"] = new { post = new { summary = "Switch to QR tab and capture PNG + decoded URL" } },
            ["/api/cloudgame/login/qrcode/image"] = new { get = new { summary = "Fetch latest QR login PNG" } },
            ["/api/cloudgame/login/qrcode/refresh"] = new { post = new { summary = "Refresh QR login code" } },
            ["/api/cloudgame/login/captcha/image"] = new { get = new { summary = "Capture login/captcha screenshot PNG" } },
            ["/api/cloudgame/login/captcha/interact"] = new { post = new { summary = "Forward click/drag/refresh interaction to login/captcha" } },
            ["/api/cloudgame/login/text"] = new { post = new { summary = "Insert text into focused input on login page" } },
            ["/api/settings"] = new
            {
                get = new { summary = "Read headless server settings" },
                put = new { summary = "Update headless server settings" }
            },
            ["/api/notify/test"] = new { post = new { summary = "Send test notification via BetterGI NotificationService" } },
            ["/api/operator/list"] = new { get = new { summary = "List remote CDP / ysInputInject operator methods" } },
            ["/api/operator/help/{method}"] = new { get = new { summary = "Describe an operator method" } },
            ["/api/operator/call"] = new { post = new { summary = "Invoke a remote CDP / ysInputInject operator method" } }
        }
    };
}
