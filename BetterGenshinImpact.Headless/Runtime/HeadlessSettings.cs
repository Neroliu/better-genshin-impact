using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace BetterGenshinImpact.Headless.Runtime;

/// <summary>
/// 无头服务端持久化设置存储（位于 <c>&lt;data-dir&gt;/headless_settings.json</c>）。
/// 与 okww / ok-nte / March7thAssistant 的 settings 结构保持对齐。
/// </summary>
public sealed class HeadlessSettingsStore
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private JsonObject _root;

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public HeadlessSettingsStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _filePath = Path.Combine(dataDir, "headless_settings.json");
        _root = LoadOrCreateDefault();
    }

    public string FilePath => _filePath;

    public JsonObject GetSnapshot(bool maskSecrets = true)
    {
        lock (_lock)
        {
            var copy = JsonNode.Parse(_root.ToJsonString()) as JsonObject ?? CreateDefault();
            if (maskSecrets && copy["server"] is JsonObject srv)
            {
                var fileTok = srv["access_token"] is JsonValue tokVal && tokVal.TryGetValue<string>(out var s) ? s : string.Empty;
                var effectiveTok = GetConfiguredAccessToken();
                srv["access_token_configured"] = !string.IsNullOrWhiteSpace(effectiveTok);
                srv["access_token"] = string.IsNullOrWhiteSpace(fileTok) ? "" : "********";
            }
            return copy;
        }
    }

    public string GetConfiguredAccessToken()
    {
        var envTok = Environment.GetEnvironmentVariable("BGI_ACCESS_TOKEN")?.Trim();
        if (!string.IsNullOrEmpty(envTok)) return envTok;
        lock (_lock)
        {
            return _root["server"]?["access_token"]?.GetValue<string>()?.Trim() ?? string.Empty;
        }
    }

    public JsonObject Update(JsonObject patch)
    {
        lock (_lock)
        {
            MergeInto(_root, patch);
            SaveLocked();
            return GetSnapshot(maskSecrets: true);
        }
    }

    public JsonObject GetTaskParams(string taskId)
    {
        lock (_lock)
        {
            if (_root["task_params"] is JsonObject allParams
                && allParams[taskId] is JsonObject taskObj)
            {
                return taskObj.DeepClone() as JsonObject ?? new JsonObject();
            }
            return new JsonObject();
        }
    }

    public JsonObject UpdateTaskParams(string taskId, JsonObject patch)
    {
        lock (_lock)
        {
            if (_root["task_params"] is not JsonObject allParams)
            {
                allParams = new JsonObject();
                _root["task_params"] = allParams;
            }
            if (allParams[taskId] is not JsonObject taskObj)
            {
                taskObj = new JsonObject();
                allParams[taskId] = taskObj;
            }
            MergeInto(taskObj, patch);
            SaveLocked();
            return taskObj.DeepClone() as JsonObject ?? new JsonObject();
        }
    }

    public (bool Enabled, int Hour, int Minute, string DefaultTask, string AccountTag) GetScheduleConfig()
    {
        lock (_lock)
        {
            var sch = _root["scheduler"] as JsonObject;
            var enabled = sch?["enabled"]?.GetValue<bool>() ?? false;
            var hour = Math.Clamp(sch?["hour"]?.GetValue<int>() ?? 4, 0, 23);
            var minute = Math.Clamp(sch?["minute"]?.GetValue<int>() ?? 30, 0, 59);
            var defaultTask = sch?["task"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(defaultTask)) defaultTask = "one_dragon";
            var accountTag = sch?["account_tag"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(accountTag)) accountTag = "default";
            return (enabled, hour, minute, defaultTask, accountTag);
        }
    }

    private JsonObject LoadOrCreateDefault()
    {
        var defaults = CreateDefault();
        if (!File.Exists(_filePath))
        {
            _root = defaults;
            SaveLocked();
            return defaults;
        }

        try
        {
            var txt = File.ReadAllText(_filePath);
            if (JsonNode.Parse(txt) is JsonObject loaded)
            {
                MergeInto(defaults, loaded);
                return defaults;
            }
        }
        catch { }

        return defaults;
    }

    private void SaveLocked()
    {
        var tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, _root.ToJsonString(WriteOptions));
        File.Move(tmp, _filePath, overwrite: true);
    }

    private static void MergeInto(JsonObject target, JsonObject patch)
    {
        foreach (var kv in patch)
        {
            if (kv.Key == "access_token" && kv.Value is JsonValue jv && jv.TryGetValue<string>(out var s) && s == "********")
            {
                continue;
            }
            if (kv.Value is JsonObject patchChild && target[kv.Key] is JsonObject targetChild)
            {
                MergeInto(targetChild, patchChild);
            }
            else
            {
                target[kv.Key] = kv.Value?.DeepClone();
            }
        }
    }

    private static JsonObject CreateDefault() => new()
    {
        ["server"] = new JsonObject
        {
            ["host"] = Environment.GetEnvironmentVariable("BGI_HOST") ?? "0.0.0.0",
            ["port"] = int.TryParse(Environment.GetEnvironmentVariable("BGI_PORT"), out var p) ? p : 5078,
            ["access_token"] = "",
            ["enable_mcp"] = true
        },
        ["cloud"] = new JsonObject
        {
            ["url"] = CdpCloud.CdpBrowserSession.CloudGenshinUrl,
            ["headless"] = !string.Equals(Environment.GetEnvironmentVariable("BGI_HEADLESS"), "false", StringComparison.OrdinalIgnoreCase),
            ["mute_audio"] = !string.Equals(Environment.GetEnvironmentVariable("BGI_MUTE_AUDIO"), "false", StringComparison.OrdinalIgnoreCase),
            ["viewport_width"] = 1920,
            ["viewport_height"] = 1080,
            ["enter_timeout_sec"] = 180
        },
        ["scheduler"] = new JsonObject
        {
            ["enabled"] = false,
            ["hour"] = 4,
            ["minute"] = 30,
            ["task"] = "one_dragon",
            ["account_tag"] = "default"
        },
        ["notify"] = new JsonObject
        {
            ["enabled"] = false
        },
        ["task_params"] = new JsonObject()
    };
}
