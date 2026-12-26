using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using EFT;
using EFT.Ballistics;
using EFT.HealthSystem;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using SPTushonka.Common.Http;

namespace AstralDivide.Client;

/// 自定义兵种的客户端这一半：SORA = 191518（底子 bossZryachiy）、Abyss = 191519（底子 bossWedge），都是 BOSS 类；服务端那一半（模板、外观、装备）在 src\CustomBots.cs。
/// 开游戏时登记兵种身份表、存档 / 请求的转换表（"191518" ⇄ 191518，IL2CPP 加不了枚举成员）、借底子的设置文件；每局开打补四档难度设置和这一局的设置样板。
/// ⚠️ 原生按档案的兵种选大脑（StandartBotBrain.Activate）、建 BOSS 专属逻辑（BotBoss.Activate），列表外的编号一律给 Scav 那套 → 这两下临时换成底子的编号、完了换回来；
/// 建兵那一步不借（不要 Zryachiy 绑在灯塔岛上的敌人表 / 急救）。
/// 敌我：SORA ↔ 邪教徒、Abyss ↔ 黑色军团友军，BTR / 圣诞老人中立，其余互为敌人（两个新兵种之间也是）；对玩家照服务端的 toPlayer（你先打她那一组，这一局就按原生翻脸）。
/// 原生数据只管单方面（它打 PMC、PMC 不打它），所以两个方向都判：同 VisitAPI 的 EscortGuard，前缀只挂游戏的第一条规则（对象死没死）—— 第一条给出结果的说了算，后面二十多条就不再问；
/// 排在最后、前面判过就不改（VisitAPI 的同伴 / 剧情 NPC 先判）；死了的对象照原生。
static class CustomBots
{
    sealed class Kind
    {
        public int Id;
        public WildSpawnType Base;
        public string Name, Friends;
        /// 对玩家的态度：neutral / ally / enemy（服务端 db/bots 的 toPlayer；每局开打先放回中立，问到了照服务端的，问不到 = 这一局中立）
        public string ToPlayer = "neutral";
        public WildSpawnType Role => (WildSpawnType)Id;
    }

    static readonly Kind[] Kinds =
    {
        new() { Id = 191518, Base = WildSpawnType.bossZryachiy, Name = "Yonagi Sora", Friends = "sectant" },
        new() { Id = 191519, Base = WildSpawnType.bossWedge, Name = "Abyss S Canis", Friends = "blackdiv" },
    };
    static readonly BotDifficulty[] Levels = { BotDifficulty.easy, BotDifficulty.normal, BotDifficulty.hard, BotDifficulty.impossible };
    /// 不算敌人的（BTR、圣诞老人）：她们和这两个之间一律中立
    static readonly WildSpawnType[] Bystanders = { WildSpawnType.shooterBTR, WildSpawnType.gifter };

    static bool typesDone, convertersDone, mappingDone, orderChecked;
    static ProfileSettings swapped;
    static WildSpawnType swappedRole;
    /// 这一局被玩家打过的组（之后按原生判，不再中立）
    static readonly HashSet<IntPtr> provoked = new();
    static readonly Dictionary<IntPtr, (IHealthController health, Il2CppSystem.Action<EBodyPart, float, DamageInfo> onHit)> watched = new();
    static readonly HashSet<string> warned = new();

    static Kind KindOf(WildSpawnType role)
    {
        var id = (int)role;
        foreach (var k in Kinds) if (k.Id == id) return k;
        return null;
    }

    static void Warn(string key, string message)
    {
        lock (warned) if (warned.Add(key)) Plugin.L.LogWarning("AstralDivide: custom bots: " + message);   // 每局开打的后台问话也会调
    }

    // ───────────────────────── 登记 ─────────────────────────

    /// 插件加载时：登记身份表 / 转换表 / 借设置文件，挂补丁。每局开打时再补一遍（Ensure：都是按编号写一行，补几遍都一样）
    public static void Apply(Harmony harmony)
    {
        Ensure(false);
        Patch(harmony);
    }

    /// quiet：成过一次的这次不再记日志（每局开打时补）；没成过的照记
    static void Ensure(bool quiet)
    {
        typesDone = Step("spawn types", SpawnTypes, quiet && typesDone);
        convertersDone = Step("save / request format", Converters, quiet && convertersDone);
        mappingDone = Step("settings files", Mapping, quiet && mappingDone);
    }

    static bool Step(string what, Func<string> f, bool quiet)
    {
        try
        {
            var done = f();
            if (!quiet) Plugin.L.LogInfo($"AstralDivide: custom bots: {what}: {done}");
            return true;
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"AstralDivide: custom bots: {what} failed (will retry at raid start): {e.GetBaseException()}");
            return false;
        }
    }

    /// 兵种身份表：BOSS、不是跟班；「对所有人都有敌意」「Scav 称呼」「台词」照底子（原生按兵种取，不在表里直接抛）
    static string SpawnTypes()
    {
        var dict = WildSpawnTypeExtension._spawnTypeSettings;
        foreach (var k in Kinds)
        {
            var b = dict[k.Base];
            dict[k.Role] = new WildSpawnTypeSettings(true, false, b.IsHostileToEverybody, b.ScavRoleKey, b.PhraseTag);
        }
        return string.Join(", ", Kinds.Select(k => $"{k.Id} ({k.Name}) is a boss like {k.Base}"));
    }

    /// 存档 / 请求的转换表：原生只认名字，加一行「"191518" ⇄ 191518」（纯数据，别补转换器本身：它的机器码和别的枚举共用）。
    /// ⚠️ 这里不许提 EnumConverter / JsonConverter / EftJsonConverters，也别用 Il2CppReferenceArray 取它们（取的时候会自己去找类型）：有的模组自带桌面版 Newtonsoft.Json.dll，
    /// 和游戏那份同名、先加载就占了名字，一碰到这些类型就 TypeLoadException，兵种登记不上、SORA 建不出来（玩家的立交桥）。所以按名字向 IL2CPP 要、只拿指针，最后只用到两张字典
    static unsafe string Converters()
    {
        var holder = IL2CPP.GetIl2CppClass("Assembly-CSharp.dll", "EFT", "EftJsonConverters");
        if (holder != IntPtr.Zero) IL2CPP.il2cpp_runtime_class_init(holder);
        var list = FieldValue(holder, "Converters", IntPtr.Zero);
        if (list == IntPtr.Zero) throw new InvalidOperationException("EFT.EftJsonConverters.Converters is not there");
        var items = (IntPtr*)(list + 4 * IntPtr.Size);   // 数组开头占四格，后面一格一个转换器
        var n = 0;
        for (var i = 0; i < (int)IL2CPP.il2cpp_array_length(list); i++)
        {
            var c = items[i];
            var type = c == IntPtr.Zero ? "" : new Il2CppSystem.Object(c).GetIl2CppType().FullName;
            if (!type.StartsWith("EFT.EnumConverter`1", StringComparison.Ordinal) || !type.Contains("EFT.WildSpawnType")) continue;
            var klass = IL2CPP.il2cpp_object_get_class(c);
            IntPtr table = FieldValue(klass, "_table", c), back = FieldValue(klass, "_backwardsTable", c);
            if (table == IntPtr.Zero || back == IntPtr.Zero) throw new InvalidOperationException(type + " has no tables");
            var read = new Il2CppSystem.Collections.Generic.Dictionary<string, WildSpawnType>(table);
            var write = new Il2CppSystem.Collections.Generic.Dictionary<WildSpawnType, string>(back);
            foreach (var k in Kinds)
            {
                read[k.Id.ToString()] = k.Role;
                write[k.Role] = k.Id.ToString();
            }
            n++;
        }
        if (n == 0) throw new InvalidOperationException("no EnumConverter<WildSpawnType> among EftJsonConverters.Converters");
        return $"{n} converter(s) now read and write {string.Join(" / ", Kinds.Select(k => k.Id))}";
    }

    /// 按名字读一个引用类型的字段（静态字段的 obj 给 0），读法同接口层自己的；类或字段不在 = 0
    static unsafe IntPtr FieldValue(IntPtr klass, string field, IntPtr obj)
    {
        var f = IL2CPP.GetIl2CppField(klass, field);
        if (f == IntPtr.Zero) return IntPtr.Zero;
        if (obj != IntPtr.Zero) return *(IntPtr*)(obj + (int)IL2CPP.il2cpp_field_get_offset(f));
        IntPtr value;
        IL2CPP.il2cpp_field_static_get_value(f, &value);
        return value;
    }

    /// 原生「借谁的设置文件」表 + 排除的难度（Zryachiy 只有 normal、Wedge 没有 hard / impossible，要别的档原生会降成能用的那档）
    static string Mapping()
    {
        var ex = BotInternalSettingsController.ExcludedDifficulties;
        foreach (var k in Kinds)
        {
            BotInternalSettingsController.MappingSettings[k.Role] = k.Base;
            if (ex != null && ex.ContainsKey(k.Base)) ex[k.Role] = ex[k.Base];
        }
        return string.Join(", ", Kinds.Select(k => $"{k.Id} uses {k.Base}'s"));
    }

    /// 四档难度设置：原生第一次用到时才读（读的是原版兵种），读完往里补底子的复制品，补了一直在
    static string Difficulty()
    {
        var parts = new List<string>();
        foreach (var k in Kinds)
        {
            foreach (var pve in new[] { true, false }) parts.Add($"{k.Id} {(pve ? "pve" : "pvp")} {TryLevels(k, pve)}");
        }
        return string.Join(", ", parts);
    }

    /// 一张表补不上不连累别的：FIKA 自己填难度表，只填 pve 那张（BotCacher_Patch），pvp 那张可能是空的
    static string TryLevels(Kind k, bool pve)
    {
        try { return AddLevels(k, pve); }
        catch (Exception e)
        {
            Warn($"levels:{k.Id}:{pve}", $"{k.Name}: could not fill the {(pve ? "pve" : "pvp")} difficulty table: {e.GetBaseException().Message}");
            return "failed";
        }
    }

    static string AddLevels(Kind k, bool pve)
    {
        if (pve) BotInternalSettingsController.GetSettings(BotDifficulty.normal, k.Base, true);     // 第一次用到才读表，先问一句让它读好（pve 排在前面）
        var all = BotInternalSettingsController.AllSettings(pve);
        if (all == null) return "not loaded";
        // 没读的那张表是空的（FIKA 只填 pve 那张），问 GetSettings 会报「Can't get settings」
        if (!Has(all, BotDifficulty.normal, k.Base)) return "not loaded";
        var added = 0;
        foreach (var d in Levels)
        {
            if (Has(all, d, k.Role)) continue;
            var s = BotInternalSettingsController.GetSettings(d, k.Base, pve);
            if (s == null) continue;
            all.Add(d, k.Role, s);
            added++;
        }
        return $"+{added}";
    }

    /// 这一局的设置样板（原生按原版兵种建）：复制底子的、兵种改成新编号。⚠️ 1.3 不补样板就建出没有曲线设置的兵
    static string AddExamples(BotSettingsController c)
    {
        var ex = c?.SettingsExample;
        if (ex == null) return "no examples";
        var added = 0;
        foreach (var k in Kinds)
            foreach (var d in Levels)
            {
                if (Has(ex, d, k.Role) || !Has(ex, d, k.Base)) continue;
                var copy = ex.Get(d, k.Base).Copy();
                copy._role = k.Role;
                ex.Add(d, k.Role, copy);
                added++;
            }
        return $"+{added}";
    }

    static bool Has(TwoDimensionalDictionary<BotDifficulty, WildSpawnType, BotSettingsComponents> t, BotDifficulty d, WildSpawnType r)
    {
        try { return t.ContainsKey(d, r); }
        catch { try { return t.Get(d, r) != null; } catch { return false; } }
    }

    static bool Has(TwoDimensionalDictionary<BotDifficulty, WildSpawnType, BotSettings> t, BotDifficulty d, WildSpawnType r)
    {
        try { return t.ContainsKey(d, r); }
        catch { try { return t.Get(d, r) != null; } catch { return false; } }
    }

    // ───────────────────────── 补丁 ─────────────────────────

    static void Patch(Harmony harmony)
    {
        One(harmony, AccessTools.Method(typeof(StandartBotBrain), nameof(StandartBotBrain.Activate)), nameof(BrainPrefix), nameof(BrainPostfix));
        One(harmony, AccessTools.Method(typeof(BotBoss), nameof(BotBoss.Activate)), nameof(BossPrefix), nameof(BossPostfix));
        One(harmony, AccessTools.Method(typeof(BotSettingsController), nameof(BotSettingsController.SetSettings)), null, nameof(RaidStart));
        var players = One(harmony, FirstRule(typeof(PlayerHostilityData)), nameof(PlayerRulePrefix), null, Priority.Low);     // 排在最后：VisitAPI 的同伴 / 剧情 NPC 先判
        var bots = One(harmony, FirstRule(typeof(BotHostilityData)), nameof(BotRulePrefix), null, Priority.Low);
        if (players && bots) Plugin.L.LogInfo("AstralDivide: custom bots: the game's first hostility rule is hooked (players and AI).");
        else Plugin.L.LogError("AstralDivide: custom bots: hostility rules not patched; SORA / Abyss fall back to their base types' hostility.");
    }

    static bool One(Harmony harmony, MethodInfo m, string prefix, string postfix, int priority = Priority.Normal)
    {
        try
        {
            if (m == null) throw new MissingMethodException("method not found");
            harmony.Patch(m, prefix: prefix == null ? null : new HarmonyMethod(typeof(CustomBots), prefix) { priority = priority },
                postfix: postfix == null ? null : new HarmonyMethod(typeof(CustomBots), postfix));
            return true;
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"AstralDivide: custom bots: could not patch {m?.DeclaringType?.Name}.{m?.Name}: {e.GetBaseException().Message}");
            return false;
        }
    }

    /// 游戏两张敌我规则表的第一条（对象死没死）判这类对象的方法。
    /// ⚠️ 别给每条规则都挂：游戏每帧把所有组 × 所有人重判一遍，28 个人时一帧要绕进来七八千次、2 毫秒多
    static MethodInfo FirstRule(Type target) => AccessTools.Method(typeof(CheckDeadTargetHostilityRule),
        nameof(CheckDeadTargetHostilityRule.EvaluateHostility), new[] { typeof(BotGroupInnerHostilityData), target });

    /// 它真的还是第一条吗：游戏更新以后换了顺序，前面那条会抢着判，日志里报出来（开一次游戏看一次）
    static void CheckOrder(BotGroupHostility group)
    {
        var rules = group?._botHostilityService;
        if (orderChecked || rules == null) return;
        orderChecked = true;
        string Name(object rule) => Type(((Il2CppObjectBase)rule).Cast<Il2CppSystem.Object>());
        string player = Name(rules.hostilityRulePlayer[0]), bot = Name(rules.hostilityRuleBot[0]);
        if (player != nameof(CheckDeadTargetHostilityRule) || bot != nameof(CheckDeadTargetHostilityRule))
            Plugin.L.LogError($"AstralDivide: custom bots: the game's first hostility rule changed (players: {player}, AI: {bot}); it may decide about SORA / Abyss before we do.");
    }

    // ───────────────────────── 每局开打 ─────────────────────────

    /// BotSettingsController.SetSettings 后缀（每局开打、建兵之前）：补登记、补难度和样板、清上一局的「被惹」、态度放回中立、问服务端对玩家的态度
    static void RaidStart(BotSettingsController __instance)
    {
        try
        {
            Ensure(true);
            ClearRaid();
            Plugin.L.LogInfo($"AstralDivide: custom bots: raid start: difficulty {Difficulty()}; this raid's examples {AddExamples(__instance)}.");
            FetchToPlayer();
        }
        catch (Exception e) { Plugin.L.LogError("AstralDivide: custom bots: raid-start setup failed, SORA / Abyss may not spawn this raid: " + e.GetBaseException()); }
    }

    static void ClearRaid()
    {
        foreach (var (_, w) in watched)
        {
            try { w.health.remove_ApplyDamageEvent(w.onHit); }
            catch { }   // 上一局的人多半已经没了，退订不上也无所谓
        }
        watched.Clear();
        provoked.Clear();
        swapped = null;
        foreach (var k in Kinds) k.ToPlayer = "neutral";
    }

    /// 后台问一次 /astraldivide/bots：问到了照服务端的；回包前建的兵、问不到的这一局都按中立判（建兵要几秒，一般赶得上）
    static void FetchToPlayer() => Task.Run(() =>
    {
        try
        {
            using var doc = JsonDocument.Parse(RequestHandler.GetJson("/astraldivide/bots") ?? "{}");
            var list = doc.RootElement;
            if (list.ValueKind == JsonValueKind.Object && list.TryGetProperty("data", out var data)) list = data;
            if (list.ValueKind != JsonValueKind.Array)
            {
                Warn("no-route", "the server did not answer /astraldivide/bots with the bot list (is the AstralDivide server mod installed?); SORA / Abyss are neutral toward the player in those raids (shown once).");
                return;
            }
            foreach (var e in list.EnumerateArray())
            {
                var k = int.TryParse(Str(e, "role"), out var id) ? Kinds.FirstOrDefault(x => x.Id == id) : null;
                var mode = Str(e, "toPlayer")?.ToLowerInvariant();
                if (k != null && mode is "neutral" or "ally" or "enemy") k.ToPlayer = mode;
            }
            Plugin.L.LogInfo("AstralDivide: custom bots: toward the player this raid: " + string.Join(", ", Kinds.Select(k => $"{k.Name} {k.ToPlayer}")));
        }
        catch (Exception e) { Plugin.L.LogWarning("AstralDivide: custom bots: could not ask the server how SORA / Abyss treat the player (neutral this raid): " + e.GetBaseException().Message); }
    });

    static string Str(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ───────────────────────── 借底子的编号 ─────────────────────────

    static void BrainPrefix(StandartBotBrain __instance) => SwapIn(__instance?._owner);
    static void BrainPostfix(StandartBotBrain __instance) => SwapOut(__instance?._owner);
    static void BossPrefix(BotBoss __instance) => SwapIn(__instance?.Owner);

    /// 建完 BOSS 逻辑：换回编号，记一条，订受伤事件（玩家打她那一组 = 被惹）
    static void BossPostfix(BotBoss __instance)
    {
        var owner = __instance?.Owner;
        if (!SwapOut(owner)) return;
        try
        {
            var k = KindOf(owner.Profile.Info.Settings.Role);
            Plugin.L.LogInfo($"AstralDivide: custom bot {owner.Profile.Info.Nickname} ({k?.Id}) up: brain {owner.Brain?.BaseBrain?.ShortName()}, "
                + $"boss logic {Type(__instance.BossLogic)}, toward the player {k?.ToPlayer}.");
            Watch(owner.GetPlayer);
            CheckOrder(owner.BotsGroup?.BotGroupHostility);
        }
        catch (Exception e) { Warn("boss", "could not finish setting up a custom bot: " + e.GetBaseException().Message); }
    }

    static string Type(Il2CppSystem.Object o) => o == null ? "none" : o.GetIl2CppType().Name;

    /// 原生按兵种选东西的那一下临时换成底子（上一次没换回来的先换回去：原方法抛异常时后缀不跑）
    static void SwapIn(BotOwner owner)
    {
        try
        {
            if (swapped != null)
            {
                swapped.Role = swappedRole;
                swapped = null;
                Warn("stale", "a role swap was left over (the game threw during a bot's activation?); restored.");
            }
            var s = owner?.Profile?.Info?.Settings;
            var k = s == null ? null : KindOf(s.Role);
            if (k == null) return;
            swapped = s;
            swappedRole = s.Role;
            s.Role = k.Base;
        }
        catch (Exception e) { Warn("swap-in", "could not lend a custom bot its base type: " + e.GetBaseException().Message); }
    }

    /// 换回来；返回 true = 这一个是我们换过的
    static bool SwapOut(BotOwner owner)
    {
        if (swapped == null || owner?.Profile?.Info?.Settings?.Pointer != swapped.Pointer) return false;
        try { swapped.Role = swappedRole; }
        catch (Exception e) { Warn("swap-out", "could not give a custom bot its own type back: " + e.GetBaseException().Message); }
        swapped = null;
        return true;
    }

    // ───────────────────────── 敌我 ─────────────────────────

    /// 「对真人」：我们的兵种那一组 + 活着的真人 → 中立 / 友军；被惹了、或者对玩家是敌人 → 原生（底子对 PMC 是敌人）
    static bool PlayerRulePrefix(BotGroupInnerHostilityData __0, PlayerHostilityData __1, ref BotHostilityStatus __result, bool __runOriginal)
    {
        if (!__runOriginal) return false;   // 前面已经判了（VisitAPI 的同伴 → 盟友 / 剧情 NPC → 中立），不改
        try
        {
            var k = __0 == null ? null : KindOf(__0.InitialBotRole);
            var p = __1?.Player;
            if (k == null || p == null || p.IsAI || p.HealthController?.IsAlive != true) return true;
            if (k.ToPlayer == "enemy" || provoked.Contains(Ptr(__0.OwnedGroup))) return true;
            __result = k.ToPlayer == "ally" ? BotHostilityStatus.Ally : BotHostilityStatus.Neutral;
            return false;
        }
        catch (Exception e)
        {
            Warn("player-rule", "hostility check (player) failed, using the game's own rule: " + e.GetBaseException().Message);
            return true;
        }
    }

    /// 「对 AI」：一边是我们的兵种 → 同一个兵种 / 对方是她那一系 = 友军，BTR / 圣诞老人 = 中立，别的（包括另一个新兵种）= 敌人；
    /// 两边都不是、对象死了 → 原生
    static bool BotRulePrefix(BotGroupInnerHostilityData __0, BotHostilityData __1, ref BotHostilityStatus __result, bool __runOriginal)
    {
        if (!__runOriginal) return false;   // 前面已经判了（VisitAPI：同伴和队友互为盟友、同伴的敌人 = 玩家的敌人……），不改
        try
        {
            var target = __1?.Player;
            if (__0 == null || target == null || target.HealthController?.IsAlive != true) return true;
            var mine = __0.InitialBotRole;
            var theirs = target.Profile?.Info?.Settings?.Role;
            if (theirs == null) return true;
            var a = KindOf(mine);
            var b = KindOf(theirs.Value);
            if (a == null && b == null) return true;
            __result = Bystanders.Contains(mine) || Bystanders.Contains(theirs.Value) ? BotHostilityStatus.Neutral
                : Friendly(a, mine, b, theirs.Value) ? BotHostilityStatus.Ally : BotHostilityStatus.Enemy;
            return false;
        }
        catch (Exception e)
        {
            Warn("bot-rule", "hostility check (AI) failed, using the game's own rule: " + e.GetBaseException().Message);
            return true;
        }
    }

    static bool Friendly(Kind a, WildSpawnType roleA, Kind b, WildSpawnType roleB)
    {
        if (a != null && b != null) return a == b;
        return a != null ? IsFriend(a, roleB) : IsFriend(b, roleA);
    }

    /// 她那一系：兵种名带 sectant（邪教徒）/ BlackDiv（黑色军团：blackDivision、pmcBotBlackDiv、bossBullyBlackDiv……）
    static bool IsFriend(Kind k, WildSpawnType other) =>
        other.ToString().IndexOf(k.Friends, StringComparison.OrdinalIgnoreCase) >= 0;

    static IntPtr Ptr(object o) => (o as Il2CppObjectBase)?.Pointer ?? IntPtr.Zero;

    // ───────────────────────── 被惹 ─────────────────────────

    /// 订她的受伤事件（每人一次）：回调要各自记着是谁挨打，受伤事件本身不带挨打的人
    static void Watch(Player p)
    {
        if (p == null || watched.ContainsKey(p.Pointer)) return;
        try
        {
            var health = p.HealthController;
            if (health == null) return;
            var victim = p;
            var onHit = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<EBodyPart, float, DamageInfo>>(
                new Action<EBodyPart, float, DamageInfo>((_, _, info) => OnHit(victim, info)));
            health.add_ApplyDamageEvent(onHit);
            watched[p.Pointer] = (health, onHit);
        }
        catch (Exception e) { Warn("watch", "could not watch a custom bot for attacks; shooting her may not make her fight back: " + e.GetBaseException().Message); }
    }

    /// ⚠️ 游戏的受伤事件：这里抛异常会打断游戏自己的伤害流程，整个包在 try 里
    static void OnHit(Player victim, DamageInfo info)
    {
        try
        {
            var by = info?.Player;
            if (by == null || by.IsAI) return;
            var g = victim?.AIData?.BotOwner?.BotsGroup;
            if (g == null || !provoked.Add(g.Pointer)) return;
            Plugin.L.LogInfo($"AstralDivide: custom bot {victim.Profile?.Info?.Nickname} was attacked by the player; her group treats the player by the game's own rules for the rest of this raid.");
            g.BotGroupHostility?.UpdateHostilityStatusForAllPlayers();
        }
        catch (Exception e) { Warn("hit", "custom bot attack check failed: " + e.GetBaseException().Message); }
    }
}
