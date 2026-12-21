using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoArtifactSalvage;
using BetterGenshinImpact.GameTask.AutoBoss;
using BetterGenshinImpact.GameTask.AutoCook;
using BetterGenshinImpact.GameTask.AutoDomain;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFishing;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation;
using BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;
using BetterGenshinImpact.GameTask.AutoStygianOnslaught;
using BetterGenshinImpact.GameTask.AutoWood;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.Model;
using BetterGenshinImpact.Pulonia.Services;

namespace BetterGenshinImpact.Headless.Runtime;

/// <summary>
/// BetterGI 无头任务配置 Schema 与中文元数据构建器：
/// 为所有任务（包括 <c>one_dragon</c>、<c>one_dragon:*</c>、<c>claim_daily_rewards</c> 及全部独立任务配置节）
/// 提供结构化 <c>fields</c>（全中文 <c>label</c> / <c>description</c> / <c>option_labels</c> / 精确 <c>kind</c>），
/// 同时保持原始 <c>config</c> JSON 键与值 100% 兼容 BetterGI <see cref="AllConfig"/> 与 <see cref="OneDragonFlowConfig"/>。
/// </summary>
public static class HeadlessTaskConfigSchema
{
    public static readonly string[] CraftingBenchCountries = ["枫丹", "稻妻", "璃月", "蒙德"];
    public static readonly string[] AdventurersGuildCountries = ["蒙德", "璃月", "稻妻", "须弥", "枫丹", "挪德卡莱"];
    public static readonly string[] LeyLineOutcropCountries = ["蒙德", "璃月", "稻妻", "须弥", "枫丹", "纳塔", "挪德卡莱", "至冬"];
    public static readonly string[] LeyLineOutcropTypes = ["启示之花", "藏金之花"];
    public static readonly string[] SereniteaPotTpTypes = ["地图传送", "尘歌壶道具"];
    public static readonly string[] SecretTreasureScheduleOptions = ["每天重复", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六", "星期日"];
    public static readonly string[] SecretTreasureGoodsOptions = ["布匹", "须臾树脂", "大英雄的经验", "流浪者的经验", "精锻用魔矿", "摩拉", "祝圣精华", "祝圣油膏"];
    public static readonly string[] SecretTreasureAllOptions = [.. SecretTreasureScheduleOptions, .. SecretTreasureGoodsOptions];
    public static readonly string[] ResinPriorityOptions = ["浓缩树脂", "原粹树脂", "须臾树脂", "脆弱树脂"];
    public static readonly string[] ArtifactStarOptions = ["1", "2", "3", "4"];
    public static readonly string[] OnlyPickEliteDropsOptions = ["Closed", "AllowAutoPickupForNonElite", "DisableAutoPickupForNonElite"];
    public static readonly string[] OneDragonCompletionOptions = ["", "无", "关闭游戏"];

    private static readonly (string KeyPrefix, string LabelPrefix)[] WeekDays =
    [
        ("Monday", "周一"),
        ("Tuesday", "周二"),
        ("Wednesday", "周三"),
        ("Thursday", "周四"),
        ("Friday", "周五"),
        ("Saturday", "周六"),
        ("Sunday", "周日")
    ];

    private sealed record FieldSpec(
        string Label,
        string Description,
        string? ForcedKind = null,
        IReadOnlyList<object>? Options = null,
        IReadOnlyDictionary<string, string>? OptionLabels = null,
        double? Minimum = null,
        double? Maximum = null);

    private static readonly Dictionary<string, string> ExtraSnakeCaseLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        // OneDragonFlowConfig 核心与通用字段
        ["enabled_tasks"] = "一条龙启用项目",
        ["crafting_bench_country"] = "合成台国家",
        ["adventurers_guild_country"] = "冒险家协会国家",
        ["daily_reward_party_name"] = "每日奖励好感队伍",
        ["weekly_domain_enabled"] = "启用按星期配置秘境",
        ["sunday_every_selected_value"] = "周日/限时秘境奖励序号",
        ["sunday_weekly_selected_value"] = "每周秘境默认奖励序号",
        ["serenitea_pot_tp_type"] = "尘歌壶进壶方式",
        ["completion_action"] = "一条龙完成后操作",

        // OneDragonFlowConfig 自动首领讨伐
        ["auto_boss_name"] = "自动首领讨伐目标",
        ["auto_boss_strategy_name"] = "自动首领战斗策略",
        ["auto_boss_team_name"] = "自动首领队伍名称",
        ["auto_boss_specify_run_count"] = "自动首领指定讨伐次数",
        ["auto_boss_run_count"] = "自动首领单日讨伐次数",
        ["auto_boss_total_run_count_limit"] = "自动首领累计次数上限",
        ["auto_boss_completed_run_count"] = "自动首领已累计次数",
        ["auto_boss_use_transient_resin"] = "自动首领使用须臾树脂",
        ["auto_boss_use_fragile_resin"] = "自动首领使用脆弱树脂",
        ["auto_boss_revive_retry_count"] = "自动首领死亡重试次数",
        ["auto_boss_return_to_statue_after_each_round"] = "自动首领每轮结束回神像",
        ["auto_boss_reward_recognition_enabled"] = "自动首领识别奖励",
        ["auto_boss_timeout"] = "自动首领战斗超时（秒）",

        // OneDragonFlowConfig 地脉花
        ["ley_line_one_dragon_mode"] = "地脉花一条龙模式",
        ["ley_line_run_count"] = "地脉花刷取次数",
        ["ley_line_resin_exhaustion_mode"] = "地脉花树脂耗尽模式",
        ["ley_line_open_mode_count_min"] = "地脉花耗尽模式取较小次数",

        // AutoDomain / AutoBoss / AutoLeyLine / AutoStygian / AutoFight 兼容旧战斗与树脂字段
        ["combat_strategy_path"] = "战斗策略",
        ["team_name"] = "队伍名称",
        ["team"] = "队伍",
        ["fight_team_name"] = "战斗队伍",
        ["team_names"] = "战斗队伍",
        ["fight_config"] = "战斗设置",
        ["specify_resin_use"] = "指定树脂使用次数（旧版兼容）",
        ["resin_priority_list"] = "树脂使用优先级（旧版兼容）",
        ["original_resin_use_count"] = "原粹树脂使用次数（旧版兼容）",
        ["original_resin20_use_count"] = "原粹树脂(20)使用次数（旧版兼容）",
        ["original_resin40_use_count"] = "原粹树脂(40)使用次数（旧版兼容）",
        ["condensed_resin_use_count"] = "浓缩树脂使用次数（旧版兼容）",
        ["transient_resin_use_count"] = "须臾树脂使用次数（旧版兼容）",
        ["fragile_resin_use_count"] = "脆弱树脂使用次数（旧版兼容）",
        ["specify_run_count"] = "指定讨伐次数（旧版兼容）",
        ["run_count"] = "讨伐次数（旧版兼容）",
        ["use_transient_resin"] = "使用须臾树脂补充（旧版兼容）",
        ["use_fragile_resin"] = "使用脆弱树脂补充（旧版兼容）",
        ["is_resin_exhaustion_mode"] = "树脂耗尽模式（旧版兼容）",
        ["open_mode_count_min"] = "耗尽模式取较小次数（旧版兼容）",
        ["count"] = "刷取次数（旧版兼容）",
        ["is_go_to_synthesizer"] = "前往合成台（旧版兼容）",

        // AutoWood
        ["after_z_sleep_delay"] = "使用小道具后额外延迟（毫秒）",
        ["wood_count_ocr_enabled"] = "启用木材数量识别",
        ["use_wonderland_refresh"] = "进出千星奇域刷新冷却",

        // AutoFishing
        ["enabled"] = "启用自动钓鱼触发器",
        ["auto_throw_rod_enabled"] = "启用自动抛竿",
        ["auto_throw_rod_time_out"] = "自动抛竿超时（秒）",

        // AutoArtifactSalvage
        ["regular_expression"] = "分解筛选正则表达式（旧版）",

        // AutoGeniusInvokation
        ["sleep_delay"] = "操作延迟（毫秒）",
        ["default_character_card_rects"] = "默认角色卡牌识别区域",
        ["my_dice_count_rect"] = "骰子数量识别区域",
        ["active_character_card_space"] = "出战角色卡牌位移距离",
        ["character_card_extend_hp_rect"] = "角色血量相对识别区域",

        // AutoCook
        ["check_interval_ms"] = "识别检测间隔（毫秒）",
        ["stop_task_when_recover_button_detected"] = "检测到恢复按钮时停止任务",

        // Internal / fallback
        ["name"] = "配置名称",
        ["next_task_id"] = "下次起始任务标识",
        ["task_enabled_list"] = "任务开关映射",
        ["task_order"] = "任务执行顺序",
        ["task_definitions"] = "任务定义映射"
    };

    private static readonly Dictionary<string, string> ExtraSnakeCaseDescriptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enabled_tasks"] = "勾选一条龙按顺序执行的内置项目或配置组",
        ["crafting_bench_country"] = "前往合成浓缩树脂的合成台所在国家",
        ["min_resin_to_keep"] = "合成浓缩树脂后保留的原粹树脂下限（0 表示全部合成）",
        ["adventurers_guild_country"] = "前往领取每日委托与探索派遣奖励的冒险家协会所在国家",
        ["daily_reward_party_name"] = "领取每日奖励前切换的游戏内队伍名称，留空使用当前队伍",
        ["party_name"] = "填写游戏内队伍名称，留空时使用当前队伍",
        ["domain_name"] = "选择要刷取的秘境名称",
        ["weekly_domain_enabled"] = "开启后按服务器时间（凌晨 4 点换日）分别使用周一至周日的秘境与队伍配置",
        ["sunday_every_selected_value"] = "周日或限时全开时，在秘境奖励列表中选择的奖励序号",
        ["sunday_weekly_selected_value"] = "开启按星期配置秘境后，单日未指定时使用的默认奖励序号",
        ["serenitea_pot_tp_type"] = "选择进入尘歌壶的方式（大地图传送或背包尘歌壶道具）",
        ["secret_treasure_objects"] = "勾选洞天百宝购买频率与商品（会自动保持频率项位于首位，全不选则不购买）",
        ["completion_action"] = "一条龙全部子任务结束后执行的操作（云端环境建议保持无）",
        ["auto_boss_name"] = "一条龙中自动首领讨伐的目标首领名称",
        ["auto_boss_strategy_name"] = "一条龙中自动首领讨伐使用的战斗策略名称",
        ["auto_boss_team_name"] = "一条龙中自动首领讨伐切换的队伍名称，留空使用当前队伍",
        ["auto_boss_specify_run_count"] = "开启后按指定次数讨伐，关闭则刷至原粹树脂耗尽",
        ["auto_boss_run_count"] = "单日指定讨伐成功领奖的次数",
        ["auto_boss_total_run_count_limit"] = "累计成功领奖次数上限（0 表示不限制）",
        ["auto_boss_completed_run_count"] = "当前已累计完成的领奖次数",
        ["auto_boss_use_transient_resin"] = "原粹树脂不足时允许消耗须臾树脂补充",
        ["auto_boss_use_fragile_resin"] = "原粹树脂不足时允许消耗脆弱树脂补充",
        ["auto_boss_revive_retry_count"] = "角色阵亡后回七天神像复苏并重试的最大次数",
        ["auto_boss_return_to_statue_after_each_round"] = "每轮领奖后返回七天神像回血再继续",
        ["auto_boss_reward_recognition_enabled"] = "开启后每轮领奖识别掉落材料名称与数量",
        ["auto_boss_timeout"] = "单场首领战斗最长等待秒数",
        ["ley_line_one_dragon_mode"] = "一条龙中执行地脉花时跳过部分前置准备流程",
        ["ley_line_run_count"] = "地脉花刷取次数（0 表示沿用自动地脉花独立配置）",
        ["ley_line_resin_exhaustion_mode"] = "持续刷取地脉花直到树脂耗尽",
        ["ley_line_open_mode_count_min"] = "耗尽模式下在刷取次数与树脂上限间取较小值",
        ["resin_usage"] = "统一树脂使用策略配置（JSON 对象）",
        ["target_items"] = "按材料名称与目标数量提前停止刷取（JSON 数组，元素为目标对象）",
        ["finish_detect_config"] = "战斗结束检测高级参数（JSON 对象）",
        ["fight_config"] = "地脉花专属战斗与结束检测配置（JSON 对象）",
        ["only_pick_elite_drops_mode"] = "控制非精英怪战斗结束后是否自动拾取掉落物",
        ["damage_number_recognition_mode"] = "战斗中识别伤害数字的方式",
        ["fishing_time_policy"] = "钓鱼任务执行时的游戏内昼夜时段策略",
        ["recognition_failure_policy"] = "圣遗物属性识别失败时的处理策略",
        ["default_character_card_rects"] = "七圣召唤角色卡牌屏幕识别矩形列表（JSON 数组）",
        ["my_dice_count_rect"] = "七圣召唤骰子数量识别矩形（JSON 对象）",
        ["character_card_extend_hp_rect"] = "七圣召唤血量相对识别矩形（JSON 对象）",
        ["country"] = "选择任务前往的国家",
        ["craft_count"] = "指定本次合成浓缩树脂的份数，留空或 0 时按保留原粹树脂数自动计算",
        ["teleport_type"] = "选择进入尘歌壶的方式（大地图传送或背包尘歌壶道具）"
    };

    private static readonly Dictionary<string, string> TaskFallbackDescriptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["one_dragon"] = "按一条龙配置依次执行邮件、合成树脂、秘境/首领/地脉、每日奖励与尘歌壶",
        ["claim_daily_rewards"] = "依次领取长效历练点、前往冒险家协会领取每日委托与探索派遣奖励并领取纪行",
        ["claim_mail"] = "打开邮箱一键领取所有邮件奖励",
        ["craft_condensed_resin"] = "前往合成台将原粹树脂合成为浓缩树脂",
        ["serenitea_pot_rewards"] = "进入尘歌壶领取洞天宝钱、好感并按配置购买洞天百宝",
        ["claim_battle_pass"] = "打开纪行界面领取已完成任务经验与等级奖励",
        ["claim_encounter_points"] = "打开冒险之证领取长效历练点奖励",
        ["auto_domain"] = "自动前往指定秘境战斗并消耗树脂领取奖励",
        ["auto_boss"] = "自动前往大世界首领讨伐并领取奖励",
        ["auto_ley_line_outcrop"] = "自动寻找并刷取启示之花或藏金之花",
        ["auto_stygian_onslaught"] = "自动挑战幽境危战并领取奖励",
        ["auto_fight"] = "执行自动战斗策略并检测战斗结束",
        ["auto_wood"] = "自动循环使用王树瑞佑伐木",
        ["auto_fishing"] = "自动抛竿、提竿与拉条钓鱼",
        ["auto_artifact_salvage"] = "按规则自动筛选并分解背包圣遗物",
        ["auto_genius_invokation"] = "按策略自动进行七圣召唤对局",
        ["auto_cook"] = "自动烹饪完美料理"
    };

    public static string GetTaskDescription(string taskId, string? existingDescription)
    {
        if (!string.IsNullOrWhiteSpace(existingDescription))
        {
            return existingDescription.Trim();
        }
        return TaskFallbackDescriptions.TryGetValue(taskId, out var desc) ? desc : string.Empty;
    }

    public static bool IsParamBackedTask(string taskId)
        => taskId is "claim_daily_rewards" or "craft_condensed_resin" or "serenitea_pot_rewards";

    public static bool IsOneDragonTask(string taskId)
        => string.Equals(taskId, "one_dragon", StringComparison.OrdinalIgnoreCase)
           || taskId.StartsWith("one_dragon:", StringComparison.OrdinalIgnoreCase);

    public static int GetEstimatedFieldCount(string taskId, string? configSectionName)
    {
        if (IsOneDragonTask(taskId)) return 60;
        return taskId switch
        {
            "claim_daily_rewards" => 2,
            "craft_condensed_resin" => 3,
            "serenitea_pot_rewards" => 2,
            _ => configSectionName is not null ? 8 : 0
        };
    }

    /// <summary>
    /// 标准化洞天百宝购买列表：若包含商品项，确保频率项（每天重复/星期一~日）位于索引 0。
    /// </summary>
    public static List<string> NormalizeSecretTreasureObjects(IEnumerable<string>? items)
    {
        var deduped = (items ?? Array.Empty<string>())
            .Select(s => (s ?? string.Empty).Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (deduped.Count == 0) return deduped;

        var schedule = deduped.FirstOrDefault(s => SecretTreasureScheduleOptions.Contains(s, StringComparer.Ordinal));
        var goods = deduped.Where(s => !SecretTreasureScheduleOptions.Contains(s, StringComparer.Ordinal)).ToList();

        if (goods.Count == 0)
        {
            return schedule is not null ? [schedule] : [];
        }

        var result = new List<string>(goods.Count + 1)
        {
            schedule ?? "每天重复"
        };
        result.AddRange(goods);
        return result;
    }

    /// <summary>
    /// 创建带默认内置项目清单的一条龙配置，避免新建/首次查看时任务开关全空。
    /// </summary>
    public static OneDragonFlowConfig CreateDefaultOneDragonConfig(string configName)
    {
        var cfg = new OneDragonFlowConfig { Name = configName };
        EnsureOneDragonTasksPopulated(cfg);
        return cfg;
    }

    public static void EnsureOneDragonTasksPopulated(OneDragonFlowConfig cfg)
    {
        if (cfg.TaskEnabledList.Count > 0) return;
        foreach (var builtIn in OneDragonTaskItem.BuiltInTaskNames)
        {
            cfg.TaskDefinitions[builtIn] = builtIn;
            cfg.TaskEnabledList[builtIn] = true;
            cfg.TaskOrder.Add(builtIn);
        }
    }

    public static (List<string> AllNames, List<string> EnabledNames) ExtractOneDragonTasks(OneDragonFlowConfig cfg)
    {
        EnsureOneDragonTasksPopulated(cfg);
        var items = OneDragonTaskItem.CreateListFromConfig(cfg);
        var allNames = new List<string>();
        var enabledNames = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Name)) continue;
            if (seen.Add(item.Name))
            {
                allNames.Add(item.Name);
            }
            if (item.IsEnabled && !enabledNames.Contains(item.Name, StringComparer.Ordinal))
            {
                enabledNames.Add(item.Name);
            }
        }
        return (allNames, enabledNames);
    }

    public static void ApplyOneDragonEnabledTasks(OneDragonFlowConfig cfg, IEnumerable<string> enabledNames)
    {
        EnsureOneDragonTasksPopulated(cfg);
        var enabledSet = new HashSet<string>(
            enabledNames.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
            StringComparer.Ordinal);
        var items = OneDragonTaskItem.CreateListFromConfig(cfg);
        var isOldFormat = cfg.TaskDefinitions.Count == 0;
        foreach (var item in items)
        {
            var key = isOldFormat ? item.Name : item.Id;
            if (cfg.TaskEnabledList.ContainsKey(key))
            {
                cfg.TaskEnabledList[key] = enabledSet.Contains(item.Name);
            }
        }
    }

    public static JsonObject BuildOneDragonTaskConfigResponse(
        string taskId,
        string displayName,
        string configName,
        OneDragonFlowConfig flowConfig)
    {
        EnsureOneDragonTasksPopulated(flowConfig);
        var (allTaskNames, enabledTaskNames) = ExtractOneDragonTasks(flowConfig);
        var defaultFlow = CreateDefaultOneDragonConfig(configName);
        var defaultNode = JsonNode.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(defaultFlow)) as JsonObject ?? new JsonObject();
        var currentNode = JsonNode.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(flowConfig)) as JsonObject ?? new JsonObject();

        // 附加扁平化的 EnabledTasks 字段，避免前端渲染 UUID 字典
        var enabledArr = new JsonArray(enabledTaskNames.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
        var defaultEnabledArr = new JsonArray(OneDragonTaskItem.BuiltInTaskNames.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
        currentNode["EnabledTasks"] = enabledArr.DeepClone();
        defaultNode["EnabledTasks"] = defaultEnabledArr.DeepClone();

        // 有序展示字段（排除内部 UUID 结构，保留全部实际配置项）
        var hiddenInternalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            nameof(OneDragonFlowConfig.Name),
            nameof(OneDragonFlowConfig.NextTaskId),
            nameof(OneDragonFlowConfig.TaskEnabledList),
            nameof(OneDragonFlowConfig.TaskOrder),
            nameof(OneDragonFlowConfig.TaskDefinitions)
        };

        var preferredOrder = new List<string>
        {
            "EnabledTasks",
            nameof(OneDragonFlowConfig.CraftingBenchCountry),
            nameof(OneDragonFlowConfig.MinResinToKeep),
            nameof(OneDragonFlowConfig.AdventurersGuildCountry),
            nameof(OneDragonFlowConfig.DailyRewardPartyName),
            nameof(OneDragonFlowConfig.PartyName),
            nameof(OneDragonFlowConfig.DomainName),
            nameof(OneDragonFlowConfig.SundayEverySelectedValue),
            nameof(OneDragonFlowConfig.WeeklyDomainEnabled),
            nameof(OneDragonFlowConfig.SundayWeeklySelectedValue),
            nameof(OneDragonFlowConfig.SereniteaPotTpType),
            nameof(OneDragonFlowConfig.SecretTreasureObjects),
            nameof(OneDragonFlowConfig.CompletionAction)
        };

        var orderedKeys = new List<string>();
        foreach (var k in preferredOrder)
        {
            if (currentNode.ContainsKey(k)) orderedKeys.Add(k);
        }
        foreach (var kv in currentNode)
        {
            if (hiddenInternalKeys.Contains(kv.Key)) continue;
            if (!orderedKeys.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                orderedKeys.Add(kv.Key);
            }
        }

        var fields = new JsonArray();
        var cleanConfig = new JsonObject();
        foreach (var key in orderedKeys)
        {
            var valNode = currentNode[key];
            var defNode = defaultNode[key];
            cleanConfig[key] = valNode?.DeepClone();

            FieldSpec spec;
            if (string.Equals(key, "EnabledTasks", StringComparison.OrdinalIgnoreCase))
            {
                var opts = allTaskNames.Cast<object>().ToList();
                var optLabels = allTaskNames.ToDictionary(n => n, n => n, StringComparer.Ordinal);
                spec = new FieldSpec(
                    Label: "一条龙启用项目",
                    Description: "勾选一条龙按顺序执行的内置项目或配置组",
                    ForcedKind: "multi_selection",
                    Options: opts,
                    OptionLabels: optLabels);
            }
            else
            {
                spec = ResolveFieldSpec("one_dragon", key, valNode);
            }

            fields.Add(BuildFieldNode(key, valNode, defNode, spec));
        }

        return new JsonObject
        {
            ["task_id"] = taskId,
            ["name"] = displayName,
            ["section"] = $"one_dragon:{configName}",
            ["config_name"] = configName,
            ["config"] = cleanConfig,
            ["fields"] = fields
        };
    }

    public static JsonObject BuildParamTaskConfigResponse(
        string taskId,
        string displayName,
        JsonObject? persistedParams)
    {
        var defaults = BuildDefaultParamObject(taskId);
        var current = defaults.DeepClone() as JsonObject ?? new JsonObject();
        if (persistedParams is not null)
        {
            foreach (var kv in persistedParams)
            {
                if (kv.Value is null) continue;
                var matchedKey = current.Select(c => c.Key)
                    .FirstOrDefault(k => string.Equals(k, kv.Key, StringComparison.OrdinalIgnoreCase));
                if (matchedKey is not null)
                {
                    current[matchedKey] = kv.Value.DeepClone();
                }
            }
        }

        var fields = new JsonArray();
        foreach (var kv in current)
        {
            var spec = ResolveFieldSpec(taskId, kv.Key, kv.Value);
            fields.Add(BuildFieldNode(kv.Key, kv.Value, defaults[kv.Key], spec));
        }

        return new JsonObject
        {
            ["task_id"] = taskId,
            ["name"] = displayName,
            ["section"] = $"task_params:{taskId}",
            ["config"] = current,
            ["fields"] = fields
        };
    }

    public static JsonObject BuildDefaultParamObject(string taskId)
    {
        return taskId switch
        {
            "claim_daily_rewards" => new JsonObject
            {
                ["country"] = new DailyRewardsParam().Country,
                ["party_name"] = new DailyRewardsParam().PartyName ?? string.Empty
            },
            "craft_condensed_resin" => new JsonObject
            {
                ["country"] = new CraftCondensedResinParam().Country,
                ["min_resin_to_keep"] = new CraftCondensedResinParam().MinResinToKeep,
                ["craft_count"] = new CraftCondensedResinParam().CraftCount ?? 0
            },
            "serenitea_pot_rewards" => new JsonObject
            {
                ["teleport_type"] = new SereniteaPotParam().TeleportType,
                ["secret_treasure_objects"] = new JsonArray()
            },
            _ => new JsonObject()
        };
    }

    public static JsonObject BuildSectionTaskConfigResponse(
        string taskId,
        string displayName,
        string sectionName,
        JsonObject sectionObj)
    {
        var defaultObj = CreateDefaultSectionNode(taskId);
        var fields = new JsonArray();

        foreach (var kv in sectionObj)
        {
            var defNode = defaultObj?[kv.Key];
            var spec = ResolveFieldSpec(taskId, kv.Key, kv.Value);
            fields.Add(BuildFieldNode(kv.Key, kv.Value, defNode, spec));
        }

        return new JsonObject
        {
            ["task_id"] = taskId,
            ["name"] = displayName,
            ["section"] = sectionName,
            ["config"] = sectionObj.DeepClone(),
            ["fields"] = fields
        };
    }

    private static JsonObject? CreateDefaultSectionNode(string taskId)
    {
        object? instance = taskId switch
        {
            "auto_domain" => new AutoDomainConfig(),
            "auto_fight" => new AutoFightConfig(),
            "auto_boss" => new AutoBossConfig(),
            "auto_ley_line_outcrop" => new AutoLeyLineOutcropConfig(),
            "auto_stygian_onslaught" => new AutoStygianOnslaughtConfig(),
            "auto_wood" => new AutoWoodConfig(),
            "auto_fishing" => new AutoFishingConfig(),
            "auto_artifact_salvage" => new AutoArtifactSalvageConfig(),
            "auto_genius_invokation" => new AutoGeniusInvokationConfig(),
            "auto_cook" => new AutoCookConfig(),
            _ => null
        };
        if (instance is null) return null;
        var raw = JsonSerializer.Serialize(instance, BetterGenshinImpact.Service.ConfigService.JsonOptions);
        return JsonNode.Parse(raw) as JsonObject;
    }

    private static FieldSpec ResolveFieldSpec(string taskId, string rawKey, JsonNode? currentVal)
    {
        var snakeKey = ToSnakeCase(rawKey);
        var label = ResolveChineseLabel(taskId, rawKey, snakeKey);
        var description = ResolveChineseDescription(taskId, rawKey, snakeKey);

        // 1. 强类型对象数组（避免渲染为 list -> "[object Object]"）
        if (snakeKey is "target_items" or "default_character_card_rects")
        {
            return new FieldSpec(label, description, ForcedKind: "json");
        }

        // 2. 枚举与已知选项字段（一律使用扁平基础类型 options + option_labels，绝不输出对象选项）
        if (snakeKey is "crafting_bench_country" || (taskId == "craft_condensed_resin" && snakeKey == "country"))
        {
            return BuildStringSelectSpec(label, description, CraftingBenchCountries);
        }

        if (snakeKey is "adventurers_guild_country" || (taskId == "claim_daily_rewards" && snakeKey == "country"))
        {
            return BuildStringSelectSpec(label, description, AdventurersGuildCountries);
        }

        if ((taskId == "auto_ley_line_outcrop" && snakeKey == "country") || IsWeeklyLeyLineCountryKey(rawKey))
        {
            var list = IsWeeklyLeyLineCountryKey(rawKey)
                ? ["", .. LeyLineOutcropCountries]
                : LeyLineOutcropCountries;
            return BuildStringSelectSpec(label, description, list, emptyLabel: "沿用自动地脉花默认配置");
        }

        if (snakeKey == "ley_line_outcrop_type" || IsWeeklyLeyLineTypeKey(rawKey))
        {
            var list = IsWeeklyLeyLineTypeKey(rawKey)
                ? ["", .. LeyLineOutcropTypes]
                : LeyLineOutcropTypes;
            return BuildStringSelectSpec(label, description, list, emptyLabel: "沿用自动地脉花默认配置");
        }

        if (snakeKey is "domain_name" or "training_guide_fallback_domain_name" || IsWeeklyDomainNameKey(rawKey))
        {
            var domains = GetSafeDomainNames();
            var list = new List<string>(domains.Count + 1) { "" };
            list.AddRange(domains);
            return BuildStringSelectSpec(label, description, list, emptyLabel: "（未选择）");
        }

        if (snakeKey is "boss_name" or "auto_boss_name")
        {
            var bosses = GetSafeBossNames();
            var list = new List<string>(bosses.Count + 1) { "" };
            list.AddRange(bosses);
            return BuildStringSelectSpec(label, description, list, emptyLabel: "（未选择）");
        }

        if (snakeKey is "sunday_selected_value" or "sunday_every_selected_value" or "sunday_weekly_selected_value"
            or "training_guide_fallback_sunday_selected_value" || IsWeeklySelectedValueKey(rawKey))
        {
            var useZeroEmpty = taskId == "one_dragon" || snakeKey is "sunday_every_selected_value" or "sunday_weekly_selected_value" || IsWeeklySelectedValueKey(rawKey);
            var opts = useZeroEmpty
                ? new object[] { "0", "1", "2", "3" }
                : new object[] { "", "1", "2", "3" };
            var optLabels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [""] = "默认/不指定",
                ["0"] = "默认/不指定",
                ["1"] = "第 1 项",
                ["2"] = "第 2 项",
                ["3"] = "第 3 项"
            };
            return new FieldSpec(label, description, ForcedKind: "select", Options: opts, OptionLabels: optLabels);
        }

        if (snakeKey is "serenitea_pot_tp_type" or "teleport_type")
        {
            return BuildStringSelectSpec(label, description, SereniteaPotTpTypes);
        }

        if (snakeKey == "secret_treasure_objects")
        {
            var opts = SecretTreasureAllOptions.Cast<object>().ToList();
            var optLabels = SecretTreasureAllOptions.ToDictionary(x => x, x => x, StringComparer.Ordinal);
            return new FieldSpec(label, description, ForcedKind: "multi_selection", Options: opts, OptionLabels: optLabels);
        }

        if (snakeKey == "resin_priority_list")
        {
            var opts = ResinPriorityOptions.Cast<object>().ToList();
            var optLabels = ResinPriorityOptions.ToDictionary(x => x, x => x, StringComparer.Ordinal);
            return new FieldSpec(label, description, ForcedKind: "multi_selection", Options: opts, OptionLabels: optLabels);
        }

        if (snakeKey == "completion_action")
        {
            var optLabels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [""] = "无（保持运行）",
                ["无"] = "无（保持运行）",
                ["关闭游戏"] = "关闭游戏",
                ["关闭软件"] = "关闭软件",
                ["关闭游戏和软件"] = "关闭游戏和软件",
                ["关机"] = "关机"
            };
            return new FieldSpec(
                label,
                description,
                ForcedKind: "select",
                Options: OneDragonCompletionOptions.Cast<object>().ToList(),
                OptionLabels: optLabels);
        }

        if (snakeKey == "only_pick_elite_drops_mode")
        {
            var optLabels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Closed"] = "关闭",
                ["AllowAutoPickupForNonElite"] = "非精英允许自动拾取",
                ["DisableAutoPickupForNonElite"] = "非精英关闭拾取"
            };
            return new FieldSpec(
                label,
                description,
                ForcedKind: "select",
                Options: OnlyPickEliteDropsOptions.Cast<object>().ToList(),
                OptionLabels: optLabels);
        }

        if (snakeKey == "max_artifact_star")
        {
            var optLabels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["1"] = "1 星及以下",
                ["2"] = "2 星及以下",
                ["3"] = "3 星及以下",
                ["4"] = "4 星及以下"
            };
            return new FieldSpec(
                label,
                description,
                ForcedKind: "select",
                Options: ArtifactStarOptions.Cast<object>().ToList(),
                OptionLabels: optLabels);
        }

        if (snakeKey == "damage_number_recognition_mode")
        {
            return new FieldSpec(
                label,
                description,
                ForcedKind: "select",
                Options: [0, 1, 2],
                OptionLabels: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["0"] = "关闭",
                    ["1"] = "OCR 文字识别",
                    ["2"] = "颜色识别"
                });
        }

        if (snakeKey == "fishing_time_policy")
        {
            return new FieldSpec(
                label,
                description,
                ForcedKind: "select",
                Options: [0, 1, 2, 3],
                OptionLabels: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["0"] = "全天",
                    ["1"] = "白天",
                    ["2"] = "夜晚",
                    ["3"] = "不调时间"
                });
        }

        if (snakeKey == "recognition_failure_policy")
        {
            return new FieldSpec(
                label,
                description,
                ForcedKind: "select",
                Options: [0, 1],
                OptionLabels: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["0"] = "跳过",
                    ["1"] = "终止"
                });
        }

        if (snakeKey == "training_guide_run_preference")
        {
            return new FieldSpec(
                label,
                description,
                ForcedKind: "select",
                Options: [0, 1],
                OptionLabels: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["0"] = "适量刷取（预留合成天赋收益）",
                    ["1"] = "充分刷取（不依赖合成天赋收益）"
                });
        }

        if (snakeKey == "boss_num")
        {
            return new FieldSpec(
                label,
                description,
                ForcedKind: "select",
                Options: [1, 2, 3],
                OptionLabels: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["1"] = "首领 1",
                    ["2"] = "首领 2",
                    ["3"] = "首领 3"
                });
        }

        // 3. 数值上下限提示
        var (min, max) = snakeKey switch
        {
            "training_guide_crafting_bonus_reserve_percent" => ((double?)0, (double?)20),
            "min_resin_to_keep" or "ley_line_run_count" or "revive_retry_count" or "auto_boss_revive_retry_count"
                or "auto_boss_total_run_count_limit" or "auto_boss_completed_run_count" or "craft_count" => (0, null),
            "auto_boss_run_count" or "run_count" => (1, 999),
            "timeout" or "auto_boss_timeout" or "whole_process_timeout_seconds" => (1, 3600),
            _ => ((double?)null, (double?)null)
        };

        return new FieldSpec(label, description, Minimum: min, Maximum: max);
    }

    private static FieldSpec BuildStringSelectSpec(
        string label,
        string description,
        IReadOnlyList<string> choices,
        string? emptyLabel = null)
    {
        var opts = new List<object>(choices.Count);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in choices)
        {
            opts.Add(item);
            labels[item] = string.IsNullOrEmpty(item) ? (emptyLabel ?? "（留空）") : item;
        }
        return new FieldSpec(label, description, ForcedKind: "select", Options: opts, OptionLabels: labels);
    }

    private static JsonObject BuildFieldNode(string key, JsonNode? valNode, JsonNode? defNode, FieldSpec spec)
    {
        var kind = spec.ForcedKind ?? InferKind(valNode, defNode);

        var obj = new JsonObject
        {
            ["key"] = key,
            ["label"] = spec.Label,
            ["description"] = spec.Description,
            ["type"] = kind,
            ["kind"] = kind,
            ["value"] = valNode?.DeepClone(),
            ["default"] = (defNode ?? valNode)?.DeepClone(),
            ["visible"] = true
        };

        if (spec.Options is { Count: > 0 })
        {
            var optsArr = new JsonArray();
            var optLabelsObj = new JsonObject();
            var seenOptStrings = new HashSet<string>(StringComparer.Ordinal);

            void AddOpt(object optVal)
            {
                var optStr = Convert.ToString(optVal, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
                if (!seenOptStrings.Add(optStr)) return;
                optsArr.Add(ToPrimitiveJsonNode(optVal));
                var display = spec.OptionLabels is not null && spec.OptionLabels.TryGetValue(optStr, out var zh)
                    ? zh
                    : (string.IsNullOrEmpty(optStr) ? "（未选择）" : optStr);
                optLabelsObj[optStr] = display;
            }

            foreach (var o in spec.Options) AddOpt(o);

            // 若当前值不在默认枚举中，追加保留以防前端下拉丢失原值
            if (kind == "select" && valNode is JsonValue curJv)
            {
                if (curJv.TryGetValue<string>(out var curStr) && !seenOptStrings.Contains(curStr))
                {
                    AddOpt(curStr);
                }
                else if (curJv.TryGetValue<int>(out var curInt) && !seenOptStrings.Contains(curInt.ToString()))
                {
                    AddOpt(curInt);
                }
            }
            else if (kind == "multi_selection" && valNode is JsonArray curArr)
            {
                foreach (var item in curArr)
                {
                    if (item is JsonValue itemJv && itemJv.TryGetValue<string>(out var itemStr) && !seenOptStrings.Contains(itemStr))
                    {
                        AddOpt(itemStr);
                    }
                }
            }

            obj["options"] = optsArr;
            obj["option_labels"] = optLabelsObj;
        }

        if (spec.Minimum.HasValue) obj["minimum"] = spec.Minimum.Value;
        if (spec.Maximum.HasValue) obj["maximum"] = spec.Maximum.Value;

        return obj;
    }

    private static JsonNode ToPrimitiveJsonNode(object value) => value switch
    {
        int i => JsonValue.Create(i)!,
        long l => JsonValue.Create(l)!,
        double d => JsonValue.Create(d)!,
        bool b => JsonValue.Create(b)!,
        _ => JsonValue.Create(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty)!
    };

    private static string InferKind(JsonNode? valNode, JsonNode? defNode)
    {
        var probe = valNode ?? defNode;
        if (probe is null) return "text";

        if (probe is JsonObject) return "json";
        if (probe is JsonArray arr)
        {
            // 数组含对象或嵌套数组时一律按 json 处理，严禁落入逗号拼接导致 [object Object]
            if (arr.Any(el => el is JsonObject or JsonArray))
            {
                return "json";
            }
            return "list";
        }
        if (probe is JsonValue jv)
        {
            if (jv.TryGetValue<bool>(out _)) return "boolean";
            if (jv.TryGetValue<int>(out _) || jv.TryGetValue<long>(out _)) return "integer";
            if (jv.TryGetValue<double>(out _) || jv.TryGetValue<decimal>(out _)) return "number";
        }
        return "text";
    }

    private static string ResolveChineseLabel(string taskId, string rawKey, string snakeKey)
    {
        // 任务专属精准标题
        if (taskId == "claim_daily_rewards")
        {
            if (snakeKey == "country") return "冒险家协会国家";
            if (snakeKey == "party_name") return "好感队伍";
        }
        if (taskId == "craft_condensed_resin" && snakeKey == "country")
        {
            return "合成台国家";
        }
        if (taskId == "auto_ley_line_outcrop" && snakeKey == "country")
        {
            return "地脉花国家";
        }

        // 周一~周日动态字段（OneDragonFlowConfig）
        foreach (var (enDay, zhDay) in WeekDays)
        {
            if (rawKey.Equals($"LeyLineRun{enDay}", StringComparison.OrdinalIgnoreCase))
                return $"{zhDay}执行地脉花";
            if (rawKey.Equals($"LeyLine{enDay}Type", StringComparison.OrdinalIgnoreCase))
                return $"{zhDay}地脉花类型";
            if (rawKey.Equals($"LeyLine{enDay}Country", StringComparison.OrdinalIgnoreCase))
                return $"{zhDay}地脉花国家";
            if (rawKey.Equals($"{enDay}PartyName", StringComparison.OrdinalIgnoreCase))
                return $"{zhDay}秘境队伍";
            if (rawKey.Equals($"{enDay}DomainName", StringComparison.OrdinalIgnoreCase))
                return $"{zhDay}秘境名称";
            if (rawKey.Equals($"{enDay}SelectedValue", StringComparison.OrdinalIgnoreCase))
                return $"{zhDay}秘境奖励序号";
        }

        // 优先复用 BetterGI 官方 PuloniaTaskFieldNames
        var puloniaName = PuloniaTaskFieldNames.GetDisplayName(snakeKey);
        if (!string.Equals(puloniaName, snakeKey, StringComparison.Ordinal))
        {
            return puloniaName;
        }

        if (ExtraSnakeCaseLabels.TryGetValue(snakeKey, out var extra))
        {
            return extra;
        }

        return rawKey;
    }

    private static string ResolveChineseDescription(string taskId, string rawKey, string snakeKey)
    {
        if (taskId == "claim_daily_rewards")
        {
            if (snakeKey == "country") return "选择前往领取每日委托与探索派遣奖励的冒险家协会所在国家";
            if (snakeKey == "party_name") return "领取每日奖励前切换的游戏内队伍名称，留空使用当前队伍";
        }

        foreach (var (enDay, zhDay) in WeekDays)
        {
            if (rawKey.Equals($"LeyLineRun{enDay}", StringComparison.OrdinalIgnoreCase))
                return $"是否在{zhDay}执行自动地脉花";
            if (rawKey.Equals($"LeyLine{enDay}Type", StringComparison.OrdinalIgnoreCase))
                return $"{zhDay}刷取的地脉花类型（留空沿用自动地脉花默认配置）";
            if (rawKey.Equals($"LeyLine{enDay}Country", StringComparison.OrdinalIgnoreCase))
                return $"{zhDay}刷取地脉花的国家（留空沿用自动地脉花默认配置）";
            if (rawKey.Equals($"{enDay}PartyName", StringComparison.OrdinalIgnoreCase))
                return $"开启按星期配置秘境后，{zhDay}刷取秘境使用的队伍名称（留空沿用默认队伍）";
            if (rawKey.Equals($"{enDay}DomainName", StringComparison.OrdinalIgnoreCase))
                return $"开启按星期配置秘境后，{zhDay}刷取的秘境名称（留空沿用默认秘境）";
            if (rawKey.Equals($"{enDay}SelectedValue", StringComparison.OrdinalIgnoreCase))
                return $"开启按星期配置秘境后，{zhDay}秘境奖励选择序号";
        }

        if (ExtraSnakeCaseDescriptions.TryGetValue(snakeKey, out var desc))
        {
            return desc;
        }

        return string.Empty;
    }

    private static bool IsWeeklyDomainNameKey(string rawKey)
        => WeekDays.Any(d => rawKey.Equals($"{d.KeyPrefix}DomainName", StringComparison.OrdinalIgnoreCase));

    private static bool IsWeeklySelectedValueKey(string rawKey)
        => WeekDays.Any(d => rawKey.Equals($"{d.KeyPrefix}SelectedValue", StringComparison.OrdinalIgnoreCase));

    private static bool IsWeeklyLeyLineTypeKey(string rawKey)
        => WeekDays.Any(d => rawKey.Equals($"LeyLine{d.KeyPrefix}Type", StringComparison.OrdinalIgnoreCase));

    private static bool IsWeeklyLeyLineCountryKey(string rawKey)
        => WeekDays.Any(d => rawKey.Equals($"LeyLine{d.KeyPrefix}Country", StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<string> GetSafeDomainNames()
    {
        try
        {
            return MapLazyAssets.Get().DomainNameList;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static IReadOnlyList<string> GetSafeBossNames()
    {
        try
        {
            return AutoBossData.SupportedBossNames;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public static string ToSnakeCase(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        return JsonNamingPolicy.SnakeCaseLower.ConvertName(name);
    }
}
