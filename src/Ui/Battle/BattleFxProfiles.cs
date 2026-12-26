using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Godot;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Battle;

// Cosmetic assignments only. No game rules, AI, card data or player saves are changed.
internal readonly record struct AttackFxProfile(string Template, Color Primary, Color Secondary, float Strength, float Duration);
internal readonly record struct EntryFxProfile(string Template, Color Primary, Color Secondary, float Strength, float Duration, bool FullScreen);
internal sealed record DiyVfxDraft(AttackFxProfile? Attack, EntryFxProfile? Entry);

internal static class BattleFxProfiles
{
    private static readonly string[] Attacks =
    [
        "throw_arrow", "throw_ice_lance", "throw_arcane_orb", "throw_rune_disc", "throw_fire_dart", "throw_magitek_bolt",
        "beam_holy", "beam_flame", "beam_lightning", "beam_frost", "beam_void", "beam_pulse",
        "fall_cross_slash", "fall_rune_burst", "fall_meteor", "fall_light_pillar", "fall_ice_shatter", "fall_thunder",
        "arc_blade", "arc_crescent", "arc_double_blades", "arc_wisp", "arc_comet", "arc_claw",
    ];
    // Opt-in additions; do not extend Attacks because it is the original stable
    // hash domain for every already-installed card.
    private static readonly string[] ExtendedAttacks =
    [
        "throw_gravity_shard", "beam_solar_helix", "fall_prism_cage", "arc_vortex_scythe",
    ];
    private static readonly string[] Locals =
    [
        "local_ripple", "local_runes", "local_crystal", "local_embers", "local_vines", "local_frost",
        "local_clockwork", "local_shadow", "local_star_rift", "local_holy", "local_feathers", "local_ghost_gate",
    ];
    private static readonly string[] Full =
    [
        "full_gate", "full_rift", "full_eclipse", "full_cathedral", "full_grimoire", "full_dragon_storm",
    ];

    // The original six are deliberately retained separately: extending the
    // catalog must NOT perturb any existing deterministic automatic card.
    private static readonly string[] ExtendedFull =
    [
        "full_aurora", "full_sigil_forge", "full_tidal_maelstrom",
        "full_crystal_bloom", "full_sword_ascension", "full_phoenix",
    ];
    // Separate hash domain: never widen historical full/extended buckets.
    private static readonly string[] HighCostFull = Full.Where(id=>id!="full_gate").Concat(ExtendedFull).ToArray();
    internal static IReadOnlyList<string> AttackTemplates { get; } = Array.AsReadOnly(Attacks.Concat(ExtendedAttacks).ToArray());
    internal static IReadOnlyList<string> LocalTemplates { get; } = Array.AsReadOnly(Locals);
    internal static IReadOnlyList<string> FullTemplates { get; } = Array.AsReadOnly(Full.Concat(ExtendedFull).ToArray());
    internal static bool IsMovieTemplate(string id) => Array.IndexOf(Full,id)>=0;
    internal static bool IsFullTemplate(string id) => IsMovieTemplate(id) || Array.IndexOf(ExtendedFull,id)>=0;
    internal static float DefaultEntryDuration(string id) => IsMovieTemplate(id)?1.15f:IsFullTemplate(id)?2.8f:.55f;
    internal static string DisplayTemplateName(string id) => id switch
    {
        "throw_arrow"=>"投掷 · 灵光箭", "throw_ice_lance"=>"投掷 · 冰晶长枪",
        "throw_arcane_orb"=>"投掷 · 奥术球", "throw_rune_disc"=>"投掷 · 符文飞轮",
        "throw_fire_dart"=>"投掷 · 炽焰飞矢", "throw_magitek_bolt"=>"投掷 · 魔导弹",
        "beam_holy"=>"激光 · 圣光", "beam_flame"=>"激光 · 炽焰",
        "beam_lightning"=>"激光 · 雷霆", "beam_frost"=>"激光 · 冰霜",
        "beam_void"=>"激光 · 虚空", "beam_pulse"=>"激光 · 脉冲",
        "fall_cross_slash"=>"天降 · 十字斩", "fall_rune_burst"=>"天降 · 符文爆发",
        "fall_meteor"=>"天降 · 陨星", "fall_light_pillar"=>"天降 · 光柱",
        "fall_ice_shatter"=>"天降 · 冰晶碎裂", "fall_thunder"=>"天降 · 落雷",
        "arc_blade"=>"弧线 · 光刃", "arc_crescent"=>"弧线 · 月牙",
        "arc_double_blades"=>"弧线 · 双刃", "arc_wisp"=>"弧线 · 幽灵",
        "arc_comet"=>"弧线 · 彗星", "arc_claw"=>"弧线 · 裂爪",
        "throw_gravity_shard"=>"投掷 · 重力棱晶", "beam_solar_helix"=>"激光 · 日轮螺旋",
        "fall_prism_cage"=>"天降 · 棱晶天牢", "arc_vortex_scythe"=>"弧线 · 涡旋裂镰",
        "local_ripple"=>"局部 · 水纹", "local_runes"=>"局部 · 法阵",
        "local_crystal"=>"局部 · 结晶", "local_embers"=>"局部 · 火星",
        "local_vines"=>"局部 · 藤蔓", "local_frost"=>"局部 · 冰霜",
        "local_clockwork"=>"局部 · 齿轮", "local_shadow"=>"局部 · 暗影",
        "local_star_rift"=>"局部 · 星裂", "local_holy"=>"局部 · 圣光",
        "local_feathers"=>"局部 · 羽翼", "local_ghost_gate"=>"局部 · 幽门",
        "full_gate"=>"全屏 · 圣门", "full_rift"=>"全屏 · 次元裂隙",
        "full_eclipse"=>"全屏 · 冥月天蚀", "full_cathedral"=>"全屏 · 神圣殿堂",
        "full_grimoire"=>"全屏 · 魔典展开", "full_dragon_storm"=>"全屏 · 龙焰风暴",
        "full_aurora"=>"全屏 · 极光王冠", "full_sigil_forge"=>"全屏 · 星炉铸阵",
        "full_tidal_maelstrom"=>"全屏 · 深海涡潮", "full_crystal_bloom"=>"全屏 · 晶棘绽放",
        "full_sword_ascension"=>"全屏 · 万剑升华", "full_phoenix"=>"全屏 · 焰羽涅槃",
        _=>id??"自动"
    };
    internal static void WarmDiyProfiles() => DiyFxProfiles.Warm();

    private sealed record ThemeRule(string[] Names, string[] Attack, string[] Entry, string FullTemplate, Color Primary, Color Secondary);
    // Ordered from strong, specific visual cues to broader motifs. Matches names,
    // not rules prose/abilities, so a minor effect text edit does not change VFX.
    private static readonly ThemeRule[] Motifs =
    [
        new(["雷电", "闪电", "雷霆", "雷鸣", "thunder", "lightning"],
            ["beam_lightning", "fall_thunder"], ["local_crystal", "local_star_rift"], "full_rift", new("D4B2FF"), new("81DEFF")),
        new(["冰雪", "寒冰", "冰霜", "冰晶", "霜", "frost", "ice", "snow"],
            ["throw_ice_lance", "beam_frost", "fall_ice_shatter"], ["local_frost", "local_crystal"], "full_gate", new("96E8FF"), new("EFF8FF")),
        new(["火焰", "烈焰", "炎", "燃烧", "flame", "inferno", "blaze"],
            ["throw_fire_dart", "beam_flame", "fall_meteor"], ["local_embers"], "full_dragon_storm", new("FF925E"), new("FFE0A3")),
        new(["人偶", "机械", "机甲", "造物", "装置", "clockwork", "mechanical", "artifact", "magitek", "puppet"],
            ["throw_magitek_bolt", "beam_pulse", "throw_rune_disc"], ["local_clockwork", "local_crystal"], "full_gate", new("81DDEB"), new("F0D591")),
        new(["幽灵", "亡灵", "死灵", "骷髅", "幽冥", "ghost", "specter", "undead", "necromancer"],
            ["arc_wisp", "beam_void"], ["local_ghost_gate", "local_shadow"], "full_eclipse", new("B29CEA"), new("9CE4CD")),
        new(["天使", "圣光", "神圣", "圣殿", "angel", "holy", "cathedral", "divine"],
            ["beam_holy", "fall_light_pillar"], ["local_holy", "local_feathers"], "full_cathedral", new("FFE5A5"), new("FFF7DC")),
        new(["黑暗", "深渊", "虚空", "暗影", "shadow", "abyss", "void", "darkness"],
            ["beam_void", "arc_crescent", "fall_rune_burst"], ["local_shadow", "local_ghost_gate"], "full_eclipse", new("9F78E4"), new("E9B2F4")),
        new(["精灵之森", "森林", "蔓藤", "树人", "花", "vine", "forest", "blossom", "flower"],
            ["throw_arrow", "arc_wisp"], ["local_vines", "local_feathers"], "full_gate", new("9AE7A2"), new("FFF0BF")),
        new(["星辰", "星光", "流星", "彗星", "银河", "astral", "meteor", "comet", "stellar"],
            ["arc_comet", "fall_meteor", "throw_arcane_orb"], ["local_star_rift", "local_ripple"], "full_rift", new("9FB9FF"), new("F8D7F7")),
        new(["巨龙", "龙王", "龙人", "飞龙", "dragon", "wyrm", "drake"],
            ["beam_flame", "arc_claw", "arc_comet"], ["local_embers", "local_ripple"], "full_dragon_storm", new("FFAD73"), new("FFEAAC")),
        new(["弓箭", "射手", "弓兵", "archer", "bowman", "arrow"],
            ["throw_arrow", "throw_rune_disc"], ["local_feathers", "local_ripple"], "full_gate", new("D9E8AE"), new("F5E0B2")),
        new(["符文", "魔法", "魔导", "魔女", "巫师", "法杖", "grimoire", "rune", "witch", "wizard", "sorcerer"],
            ["throw_arcane_orb", "throw_rune_disc", "fall_rune_burst"], ["local_runes", "local_crystal"], "full_grimoire", new("B7A0FF"), new("99D5FF")),
        new(["剑士", "剑圣", "剑客", "骑士", "双剑", "利刃", "blade", "sword", "knight", "duelist"],
            ["arc_blade", "arc_double_blades", "fall_cross_slash"], ["local_ripple", "local_holy"], "full_gate", new("F8D598"), new("EDF5FF")),
        new(["狼", "兽", "虎", "爪", "wolf", "beast", "claw", "tiger"],
            ["arc_claw", "arc_double_blades", "arc_crescent"], ["local_ripple", "local_embers"], "full_dragon_storm", new("F3AC87"), new("F5DCBA")),
    ];

    private static uint Hash(CardDef def, string salt)
    {
        // UTF-8 FNV-1a, explicit invariant IDs. Do not include the current
        // active pool so sharing the same package across pools doesn't silently
        // change its look. Pool is an optional explicit override qualifier.
        string identity = salt + "|" + (def?.PackId ?? "") + "|" +
            (def?.CardId ?? 0).ToString(CultureInfo.InvariantCulture);
        uint h = 2166136261;
        foreach (byte b in Encoding.UTF8.GetBytes(identity))
            h = unchecked((h ^ b) * 16777619);
        return h;
    }

    private static string Pick(string[] items, uint h) => items[(int)(h % (uint)items.Length)];
    private static float Unit(uint hash) => (hash & 65535) / 65535f;
    private static ThemeRule Motif(CardDef def)
    {
        string name = (def?.NameChs ?? "") + "\n" + (def?.Name ?? "");
        foreach (var rule in Motifs)
            foreach (var word in rule.Names)
                if (name.Contains(word, StringComparison.OrdinalIgnoreCase)) return rule;
        return null;
    }

    private static (Color primary, Color secondary) ColorsFor(CardDef def, ThemeRule rule)
    {
        var clan = SvWbTheme.ClanColor(def?.Clan.IsValid == true ? def.Clan.Name : null);
        if (rule != null) return (rule.Primary, rule.Secondary.Lerp(clan, .22f));
        // Fallback hue is stable and fully visible against the warm stone board.
        float hue = Unit(Hash(def, "hue"));
        var color = clan.Lerp(Color.FromHsv(hue, .53f, .96f), .43f);
        return (color.Lerp(Colors.White, .19f), color.Lerp(Colors.White, .53f));
    }

    public static AttackFxProfile Attack(CardDef def, string poolId = null)
        => (def?.Kind == CardKind.Follower ? DiyFxProfiles.Get(def.PackId,def.CardId).Attack : null)
            ?? FindOverride(def,poolId)?.Attack ?? AutomaticAttack(def);

    // Presentation-only calibration: faster and visibly larger without
    // mutating the card's persisted DIY template, strength or duration.
    // Both the real combat cast and the actual DIY preview use it exactly once.
    internal static AttackFxProfile PresentationAttack(AttackFxProfile profile)
    {
        var args=OS.GetCmdlineUserArgs();
        if (Array.Exists(args,a=>a.StartsWith("--vfx-shot=",StringComparison.Ordinal)) &&
            Array.Exists(args,a=>a=="--legacy-attack-cinematic")) return profile;
        return profile with { Duration=Math.Clamp(profile.Duration*.68f,.30f,.57f),
            Strength=Math.Clamp(profile.Strength*1.42f,.15f,2.0f) };
    }

    // Only these distinct future card-name keywords may introduce automatic
    // assignments for the novel effects. The installed source and release
    // pack catalogs (45 packs / 5461 names each) currently have no matches.
    private static string NovelAttack(CardDef def)
    {
        string name = (def?.NameChs ?? "") + "\n" + (def?.Name ?? "");
        if(name.Contains("重力棱晶",StringComparison.Ordinal) || name.Contains("gravity shard",StringComparison.OrdinalIgnoreCase))
            return "throw_gravity_shard";
        if(name.Contains("日轮螺旋",StringComparison.Ordinal) || name.Contains("solar helix",StringComparison.OrdinalIgnoreCase))
            return "beam_solar_helix";
        if(name.Contains("棱晶天牢",StringComparison.Ordinal) || name.Contains("prism cage",StringComparison.OrdinalIgnoreCase))
            return "fall_prism_cage";
        if(name.Contains("涡旋裂镰",StringComparison.Ordinal) || name.Contains("vortex scythe",StringComparison.OrdinalIgnoreCase))
            return "arc_vortex_scythe";
        return null;
    }

    internal static AttackFxProfile AutomaticAttack(CardDef def)
    {
        var rule = Motif(def);
        var (primary, secondary) = ColorsFor(def, rule);
        var template = NovelAttack(def) ?? Pick(rule?.Attack ?? Attacks, Hash(def, "attack-template"));
        float strength = def?.IsToken == true ? .74f : .88f + Math.Clamp((def?.Rarity ?? 1) - 1, 0, 3) * .085f;
        var result = new AttackFxProfile(template, primary, secondary, strength, .50f + .20f * Unit(Hash(def, "attack-time")));
        return result;
    }

    private static bool SacredGateName(CardDef def)
    {
        string name = (def?.NameChs ?? "") + "\n" + (def?.Name ?? "");
        return new[] { "多萝西", "桃乐丝", "次元超越", "超越次元" }.Any(word =>
            name.Contains(word, StringComparison.Ordinal));
    }

    private static EntryFxProfile SacredGate(CardDef def)
    {
        var (primary, secondary) = ColorsFor(def, Motif(def));
        return new("full_gate", primary, secondary, 1.15f,
            .95f + .35f * Unit(Hash(def, "entry-time")), true);
    }

    // Explicit, cosmetic spell cinematics are separate from follower entrance.
    // No random full-screen spell assignments. A future named override may
    // use any of the other five movie templates.
    public static EntryFxProfile? Spell(CardDef def, string poolId = null)
    {
        if (def?.Kind != CardKind.Spell) return null;
        // Explicit user-selected DIY profile wins only for this exact card.
        // The default sacred-gate name rule is otherwise untouched.
        if (DiyFxProfiles.Get(def.PackId,def.CardId).Entry is { FullScreen:true } manual) return manual;
        if (AutomaticSpell(def) is {} automatic) return automatic;
        var custom = FindOverride(def, poolId)?.Entry;
        return custom is { FullScreen: true } fx && fx.Template != "full_gate" ? fx : null;
    }

    internal static EntryFxProfile? AutomaticSpell(CardDef def)
        => def?.Kind==CardKind.Spell && SacredGateName(def)?SacredGate(def):null;

    internal static EntryFxProfile? ManualAmuletEntry(CardDef def)
        => def?.Kind==CardKind.Amulet?DiyFxProfiles.Get(def.PackId,def.CardId).Entry:null;

    public static EntryFxProfile Entry(CardDef def, string poolId = null)
    {
        if((def?.Kind is CardKind.Follower or CardKind.Amulet) &&
           DiyFxProfiles.Get(def.PackId,def.CardId).Entry is {} manual) return manual;
        var result=AutomaticEntry(def);
        if(def?.Kind==CardKind.Follower && SacredGateName(def)) return result;
        bool eligible=def is { Kind:CardKind.Follower,Rarity:>=4,IsToken:false };
        var custom=FindOverride(def,poolId)?.Entry;
        if(custom.HasValue && (!custom.Value.FullScreen || (eligible && custom.Value.Template!="full_gate")))
        {
            // A cosmetic installation override may not defeat the new default.
            // An explicit user DIY choice above remains untouched.
            if(!RequiresFullEntry(def) || custom.Value.FullScreen) return custom.Value;
        }
        return result;
    }

    // Independent secondary hash only for formerly local, eligible cards.
    // Six legacy movie buckets (including sacred-gate exclusions) keep
    // their exact historical mapping. No card receives two cinematics.
    private static string PickExtendedFull(CardDef def)
    {
        string name=(def?.NameChs??"")+"\n"+(def?.Name??"");
        string[] ids=ExtendedFull;
        string[][] keywords=[
            ["极光","星光","星辰","虹光","月光"],
            ["机械","锻造","齿轮","造物","装置","炼金"],
            ["深海","潮汐","海洋","浪潮","海渊","海"],
            ["晶","宝石","棘","冰"],
            ["剑","刃","武神","骑士","斩"],
            ["凤凰","凤","不死鸟","焰","炎","羽"]
        ];
        for(int i=0;i<keywords.Length;i++)
            foreach(string word in keywords[i])
                if(name.Contains(word,StringComparison.Ordinal))return ids[i];
        return Pick(ids,Hash(def,"entry-extra-template-v1")>>16);
    }

    internal static bool RequiresFullEntry(CardDef def) => def is { Kind: CardKind.Follower, BaseCost: >= 9 };

    internal static EntryFxProfile AutomaticEntry(CardDef def)
    {
        var before=AutomaticEntryBeforeHighCost(def);
        if(!RequiresFullEntry(def) || before.FullScreen) return before;
        var motif=Motif(def);
        var template=motif?.FullTemplate is string themed && Array.IndexOf(HighCostFull,themed)>=0
            ? themed : Pick(HighCostFull,Hash(def,"entry-high-cost-template-v1"));
        return before with { Template=template, Strength=1.15f,
            Duration=DefaultEntryDuration(template), FullScreen=true };
    }

    // The original policy is kept intact for reproducible default-map audit.
    internal static EntryFxProfile AutomaticEntryBeforeHighCost(CardDef def)
    {
        var rule = Motif(def);
        var (primary, secondary) = ColorsFor(def, rule);
        // Sacred Gate is reserved for the explicitly named cards, regardless
        // of rarity or generation. The other five templates keep their old
        // deterministic allocation, including the original hash/modulus.
        if (def?.Kind == CardKind.Follower && SacredGateName(def)) return SacredGate(def);
        bool eligible = def is { Kind: CardKind.Follower, Rarity: >= 4, IsToken: false };
        bool full = eligible && Hash(def, "entry-full") % 12 == 0;
        string oldFull = full ? rule?.FullTemplate ?? Pick(Full, Hash(def, "entry-full-template") >> 16) : "";
        full = full && oldFull != "full_gate";
        bool extra=eligible && oldFull.Length==0 && Hash(def,"entry-extra-v1")%18==0;
        string template = full ? oldFull : extra ? PickExtendedFull(def)
            : Pick(rule?.Entry ?? Locals, Hash(def, "entry-local-template"));
        full=full||extra;
        float strength = def?.IsToken == true ? .70f : full ? 1.15f : .87f + .06f * Math.Clamp((def?.Rarity ?? 1) - 1, 0, 3);
        float t = Unit(Hash(def, "entry-time"));
        var result = new EntryFxProfile(template, primary, secondary, strength, extra ? DefaultEntryDuration(template) : full ? .95f + .35f * t : .40f + .25f * t, full);
        // Non-follower default gameplay still uses its original ordinary
        // board-entry animation; the local_ripple is its DIY preview stand-in.
        if(def?.Kind==CardKind.Amulet)
            return new("local_ripple",primary,secondary,.75f,.55f,false);
        return result;
    }

    private sealed record Override(AttackFxProfile? Attack, EntryFxProfile? Entry);
    private static readonly Lazy<Dictionary<(string pool, string pack, int id), Override>> Overrides = new(ReadOverrides);

    private static Override FindOverride(CardDef def, string poolId)
    {
        if (def == null) return null;
        var rows = Overrides.Value;
        var general = rows.GetValueOrDefault(("", def.PackId ?? "", def.CardId));
        if (!string.IsNullOrEmpty(poolId) && rows.TryGetValue((poolId, def.PackId ?? "", def.CardId), out var specific))
            return new Override(specific.Attack ?? general?.Attack, specific.Entry ?? general?.Entry);
        return general;
    }

    // Optional assets/vfx/profiles.json. Only this read-only, cosmetic file is
    // considered; no player preferences/saves and no network. Entire invalid
    // file is rejected rather than accepting ambiguous or partial assignments.
    // {"schema":1,"cards":[{"pack":"基本卡","id":10001120,"attack":{
    // "template":"arc_blade","primary":"#D8C17F","secondary":"#FAEACC","strength":1,"duration":0.6}}]}
    private static Dictionary<(string, string, int), Override> ReadOverrides()
    {
        var result = new Dictionary<(string, string, int), Override>();
        try
        {
            string path = ContentPaths.FilePath("assets", "vfx", "profiles.json");
            if (!File.Exists(path)) return result;
            using var file = File.OpenRead(path);
            if (file.Length > 131072) throw new FormatException("profile file exceeds 128 KiB");
            using var doc = JsonDocument.Parse(file);
            var root = doc.RootElement;
            Shape(root, ["schema", "cards"], []);
            if (root.GetProperty("schema").GetInt32() != 1) throw new FormatException("schema");
            var rows = root.GetProperty("cards");
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 512) throw new FormatException("cards");
            foreach (var row in rows.EnumerateArray())
            {
                Shape(row, ["pack", "id"], ["pool", "attack", "entry"]);
                string pool = row.TryGetProperty("pool", out var pp) ? Key(pp) : "";
                string pack = Key(row.GetProperty("pack"));
                int id = row.GetProperty("id").GetInt32();
                if (id <= 0) throw new FormatException("card ID");
                AttackFxProfile? attack = null;
                EntryFxProfile? entry = null;
                if (row.TryGetProperty("attack", out var a))
                {
                    var (template, primary, secondary, strength, duration) = ParseFx(a);
                    if (!AttackTemplates.Contains(template) || duration < .50f || duration > .70f) throw new FormatException("attack template/duration");
                    attack = new(template, primary, secondary, strength, duration);
                }
                if (row.TryGetProperty("entry", out var e))
                {
                    var (template, primary, secondary, strength, duration) = ParseFx(e);
                    bool full = IsFullTemplate(template);
                    if ((!full && Array.IndexOf(Locals, template) < 0) ||
                        duration < (IsMovieTemplate(template) ? .95f : full ? 1.5f : .40f) || duration > (IsMovieTemplate(template) ? 1.30f : full ? 3.5f : .65f))
                        throw new FormatException("entry template/duration");
                    entry = new(template, primary, secondary, strength, duration, full);
                }
                if (attack == null && entry == null || !result.TryAdd((pool, pack, id), new(attack, entry)))
                    throw new FormatException("empty/duplicate card override");
            }
            return result;
        }
        catch (Exception ex)
        {
            GD.PushWarning("[BattleFxProfiles] Invalid override file; using deterministic profiles: " + ex.GetType().Name);
            return new();
        }
    }

    private static string Key(JsonElement value)
    {
        string text = value.GetString();
        if (string.IsNullOrWhiteSpace(text) || text.Length > 160 || text.Trim() != text)
            throw new FormatException("identity");
        return text;
    }

    internal static void Shape(JsonElement obj, string[] required, string[] optional)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw new FormatException("object expected");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
            if (!seen.Add(prop.Name) || Array.IndexOf(required, prop.Name) < 0 && Array.IndexOf(optional, prop.Name) < 0)
                throw new FormatException("duplicate/unknown field");
        foreach (string key in required)
            if (!seen.Contains(key)) throw new FormatException("missing field");
    }

    private static Color HexColor(JsonElement value)
    {
        string text = value.GetString();
        if (text == null || text.Length != 7 || text[0] != '#' ||
            !uint.TryParse(text.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
            throw new FormatException("color must be #RRGGBB");
        return new Color(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f);
    }

    internal static (string, Color, Color, float, float) ParseFx(JsonElement obj)
    {
        Shape(obj, ["template", "primary", "secondary", "strength", "duration"], []);
        string template = obj.GetProperty("template").GetString();
        var primary = HexColor(obj.GetProperty("primary"));
        var secondary = HexColor(obj.GetProperty("secondary"));
        float strength = obj.GetProperty("strength").GetSingle(), duration = obj.GetProperty("duration").GetSingle();
        if (!float.IsFinite(strength) || strength < .35f || strength > 1.35f || !float.IsFinite(duration))
            throw new FormatException("strength/duration");
        return (template, primary, secondary, strength, duration);
    }
}
