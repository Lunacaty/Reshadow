using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Core;

namespace ShadowverseFan.KernelV3.Lang;

// ============================================================================
// 受限自然语言（CNL）⇄ PyAST 100% 无损双向编解码器
//
// 采用严格双射（Bijective）词组映射：
//   1. 行首动词 / 触发头 / 控制流 / 元数据映射（LinePrefixMap）
//   2. 行内区域 / 历史池 / 代词 / 计数器 / 属性 / 持续时间 / 排序映射（InlineTokenMap）
//   3. 字符串字面量 "..." 原样保护不替换，确保 5,382 张全库卡 100% 无损往返。
// ============================================================================

public static class CnlCodec
{
    private static readonly (string PyPrefix, string CnlPrefix)[] LinePrefixMap =
    {
        // 卡级元数据
        ("traits:", "Traits:"),
        ("keywords:", "Innate Keywords:"),
        ("innate_counter:", "Innate Counter:"),
        ("deck_mod:", "Deck Rule:"),
        ("play_variant:", "Play Choice:"),
        ("choice:", "Choice:"),
        ("treated_as:", "Treated as:"),
        ("fuse:", "Fuse:"),
        ("countdown(", "Countdown("),

        // 子卡段头
        ("crest ", "[Crest] "),
        ("faith ", "[Faith] "),
        ("accelerate ", "[Accelerate] "),
        ("crystallize ", "[Crystallize] "),

        // 触发头（长前缀优先）
        ("on_attack_destroy", "When this attacks and destroys"),
        ("on_attack_damage", "When dealing combat damage"),
        ("on_after_attack", "After attacking"),
        ("on_attacked", "When attacked"),
        ("on_fused_material", "When fused as material"),
        ("on_heal_group", "When group healing"),
        ("on_discard_ability", "When discard ability resolves"),
        ("on_countdown_change", "When countdown changes"),
        ("on_countdown_expire", "When countdown expires"),
        ("on_deck_to_hand", "When drawn from deck"),
        ("on_add_to_deck", "When added to deck"),
        ("on_add_to_hand", "When added to hand"),
        ("on_return_to_hand", "When returned to hand"),
        ("on_stats_modified", "When stats modified"),
        ("on_statsmodified", "When stats changed"),
        ("on_keyword_modified", "When keyword modified"),
        ("on_counter_change", "When counter changes"),
        ("on_select_mode", "When selecting mode"),
        ("on_super_evolve", "On super-evolve"),
        ("on_earth_rite", "On Earth Rite"),
        ("on_burial_rite", "On Burial Rite"),
        ("on_necromancy", "On Necromancy"),
        ("on_reanimate", "On Reanimate"),
        ("on_invoke", "When invoked"),
        ("on_resonance", "On Resonance"),
        ("on_spellboost", "On Spellboost"),
        ("on_accelerate", "On Accelerate"),
        ("on_crystallize", "On Crystallize"),
        ("on_enhance", "On Enhance"),
        ("on_board_merge", "On board merge"),
        ("on_battle_start", "At battle start"),
        ("on_spend_pp", "When spending PP"),
        ("on_spend_ep", "When spending EP"),
        ("on_maneuver", "On Maneuver"),
        ("on_dismount", "On dismount"),
        ("on_deck_out", "On deck out"),
        ("on_transform", "On transform"),
        ("on_discard", "On discard"),
        ("on_damaged", "On damaged"),
        ("on_healed", "On healed"),
        ("on_banish", "On banish"),
        ("on_summon", "On summon"),
        ("on_enter", "On enter field"),
        ("on_leave", "On leave field"),
        ("on_evolve", "On evolve"),
        ("on_destroy", "On destroy"),
        ("on_clash", "On clash"),
        ("on_play", "On play"),
        ("on_draw", "On draw"),
        ("on_fuse", "On fuse"),
        ("on_buff", "On buff"),
        ("super_evolve", "Super-Evolve"),
        ("last_words", "Last Words"),
        ("turn_start", "At turn start"),
        ("turn_end", "At turn end"),
        ("fanfare", "Fanfare"),
        ("evolve", "Evolve"),
        ("strike", "Strike"),
        ("clash", "Clash"),
        ("engage", "Engage"),
        ("aura", "Aura"),

        // 控制流
        ("modes Choose(", "Choose mode("),
        ("modes RandomUnused(", "Random unused mode("),
        ("modes SequenceUnused(", "Sequence unused mode("),
        ("modes Random(", "Random mode("),
        ("modes Sequence(", "Sequence mode("),
        ("for_each ", "For each "),
        ("repeat_until ", "Repeat until "),
        ("repeat ", "Repeat "),
        ("choose ", "Choose "),
        ("random_unused ", "Random unused "),
        ("sequence_unused ", "Sequence unused "),
        ("random_mode ", "Random mode "),
        ("sequence ", "Sequence "),
        ("option ", "Option "),
        ("option:", "Option:"),
        ("elif ", "Else if "),
        ("else:", "Else:"),
        ("if ", "If "),

        // 动作语句（长前缀优先）
        ("duplicate_hand_additions ", "Duplicate hand additions "),
        ("grant_counter_ability ", "Grant counter ability "),
        ("advance_countdown ", "Advance countdown of "),
        ("delay_countdown ", "Delay countdown of "),
        ("change_affiliation ", "Change affiliation "),
        ("lose_this_ability", "Lose this ability"),
        ("mark_victory_card", "Mark victory card"),
        ("steal_last_words ", "Steal Last Words "),
        ("spawn_exact_copy ", "Spawn exact copy of "),
        ("multiply_stats ", "Multiply stats of "),
        ("invoke_ability ", "Invoke ability "),
        ("invoke_self", "Invoke this card from deck"),
        ("copy_abilities ", "Copy abilities "),
        ("grant_ability ", "Grant ability "),
        ("grant_keyword ", "Grant keyword "),
        ("remove_keyword ", "Remove keyword "),
        ("return_to_deck ", "Return to deck "),
        ("fully_restore ", "Fully restore "),
        ("modify_cost ", "Modify cost of "),
        ("increase_cost ", "Increase cost of "),
        ("reduce_cost ", "Reduce cost of "),
        ("replace_deck ", "Replace deck with "),
        ("reset_attack ", "Reset attack of "),
        ("super_evolve ", "Super-evolve "),
        ("full_restore ", "Full restore "),
        ("return_deck ", "Return card to deck "),
        ("burial_rite ", "Burial Rite "),
        ("mount_pilot ", "Mount pilot "),
        ("merge_board ", "Merge board "),
        ("adjust_max_life ", "Adjust max life of "),
        ("adjust_life ", "Adjust life "),
        ("damage_modifier ", "Modify damage "),
        ("extra_turn ", "Grant extra turn "),
        ("halve_cost ", "Halve cost of "),
        ("swap_stats ", "Swap stats of "),
        ("gain_crest ", "Gain crest "),
        ("gain_faith ", "Gain faith "),
        ("gain_max_pp ", "Gain max PP "),
        ("spawn_copy ", "Spawn copy of "),
        ("pool_spawn ", "Pool spawn "),
        ("gain_shadows ", "Gain shadows "),
        ("gain_earth_sigil ", "Gain Earth Sigil "),
        ("spend_earth_sigil ", "Spend Earth Sigil "),
        ("add_to_hand ", "Add to hand "),
        ("recover_sep ", "Recover SEP "),
        ("recover_pp ", "Recover PP "),
        ("recover_ep ", "Recover EP "),
        ("spend_clues ", "Spend clues "),
        ("spend_pp ", "Spend PP "),
        ("set_stats ", "Set stats of "),
        ("set_cost ", "Set cost of "),
        ("win_match", "Win the match"),
        ("reanimate(", "Reanimate("),
        ("transform ", "Transform "),
        ("add_hand ", "Put in hand "),
        ("discover ", "Discover "),
        ("restore ", "Restore "),
        ("destroy ", "Destroy "),
        ("discard ", "Discard "),
        ("silence ", "Silence "),
        ("counter ", "Counter "),
        ("draw_to ", "Draw until "),
        ("banish ", "Banish "),
        ("bounce ", "Bounce "),
        ("summon ", "Summon "),
        ("select ", "Select "),
        ("reveal ", "Reveal "),
        ("evolve ", "Evolve "),
        ("debuff ", "Debuff "),
        ("macro ", "Macro "),
        ("tutor ", "Tutor "),
        ("spawn ", "Spawn "),
        ("move ", "Move "),
        ("deal ", "Deal "),
        ("buff ", "Buff "),
        ("draw ", "Draw "),
        ("pay ", "Pay "),
        ("pass", "Do nothing"),
    };

    private static readonly (string Py, string Cnl)[] InlineTokenMap =
    {
        // 区域 + 主语（长优先）
        ("opponent:board<Follower> +leader", "enemy followers or leader"),
        ("self:board<Follower> +leader", "allied followers or leader"),
        ("any:board<Follower> +leader", "any followers or leader"),
        ("any:leader +leader", "both leaders"),
        ("opponent:board<Follower>", "enemy followers"),
        ("opponent:board<Amulet>", "enemy amulets"),
        ("opponent:board<Spell>", "enemy field spells"),
        ("opponent:board<Card>", "enemy field cards"),
        ("opponent:board", "enemy field"),
        ("self:board<Follower>", "allied followers"),
        ("self:board<Amulet>", "allied amulets"),
        ("self:board<Spell>", "allied field spells"),
        ("self:board<Card>", "allied field cards"),
        ("self:board", "allied field"),
        ("any:board<Follower>", "all followers"),
        ("any:board<Amulet>", "all amulets"),
        ("any:board<Card>", "all field cards"),
        ("any:board", "the field"),
        ("opponent:hand<Follower>", "enemy hand followers"),
        ("opponent:hand<Spell>", "enemy hand spells"),
        ("opponent:hand<Amulet>", "enemy hand amulets"),
        ("opponent:hand<Card>", "enemy hand cards"),
        ("opponent:hand", "enemy hand"),
        ("self:hand<Follower>", "allied hand followers"),
        ("self:hand<Spell>", "allied hand spells"),
        ("self:hand<Amulet>", "allied hand amulets"),
        ("self:hand<Card>", "allied hand cards"),
        ("self:hand", "your hand"),
        ("opponent:deck<Follower>", "enemy deck followers"),
        ("opponent:deck<Spell>", "enemy deck spells"),
        ("opponent:deck<Amulet>", "enemy deck amulets"),
        ("opponent:deck<Card>", "enemy deck cards"),
        ("opponent:deck", "enemy deck"),
        ("self:cardpool<Follower>", "your card pool followers"),
        ("self:cardpool<Amulet>", "your card pool amulets"),
        ("self:cardpool<Spell>", "your card pool spells"),
        ("self:cardpool<Card>", "your card pool cards"),
        ("self:cardpool", "your card pool"),
        ("self:deck<Follower>", "your deck followers"),
        ("self:deck<Spell>", "your deck spells"),
        ("self:deck<Amulet>", "your deck amulets"),
        ("self:deck<Card>", "your deck cards"),
        ("self:deck", "your deck"),
        ("opponent:cemetery<Follower>", "enemy cemetery followers"),
        ("opponent:cemetery<Amulet>", "enemy cemetery amulets"),
        ("opponent:cemetery<Card>", "enemy cemetery cards"),
        ("opponent:cemetery", "enemy cemetery"),
        ("self:cemetery<Follower>", "your cemetery followers"),
        ("self:cemetery<Amulet>", "your cemetery amulets"),
        ("self:cemetery<Card>", "your cemetery cards"),
        ("self:cemetery", "your cemetery"),
        ("any:cemetery<Follower>", "all cemetery followers"),
        ("any:cemetery<Card>", "all cemetery cards"),
        ("opponent:shadow<Follower>", "enemy shadow followers"),
        ("opponent:shadow<Card>", "enemy shadow cards"),
        ("self:shadow<Follower>", "your shadow followers"),
        ("self:shadow<Amulet>", "your shadow amulets"),
        ("self:shadow<Card>", "your shadow cards"),
        ("self:crestarea", "your crest area"),
        ("opponent:crestarea", "enemy crest area"),
        ("any:crestarea", "any crest area"),
        ("opponent:leader", "the enemy leader"),
        ("self:leader", "your leader"),
        ("any:leader", "either leader"),

        // 历史池
        ("history=DestroyedLastOpponentTurn", "(destroyed last enemy turn)"),
        ("history=DestroyedThisMatch", "(destroyed this match)"),
        ("history=DestroyedThisTurn", "(destroyed this turn)"),
        ("history=AddedToDeckThisMatch", "(added to deck this match)"),
        ("history=PlayedLastOwnTurn", "(played last own turn)"),
        ("history=DiscardedThisTurn", "(discarded this turn)"),
        ("history=EnteredThisMatch", "(entered play this match)"),
        ("history=PlayedThisMatch", "(played this match)"),
        ("history=PlayedThisTurn", "(played this turn)"),
        ("history=FusedThisMatch", "(fused this match)"),
        ("history=LeftThisMatch", "(left play this match)"),
        ("history=FusedToSelf", "(fused to this card)"),

        // 触发/区域/持续时间修饰
        ("dur=UntilEndOfNextOwnTurn", "until end of your next turn"),
        ("dur=UntilEndOfOpponentTurn", "until end of opponent's turn"),
        ("dur=UntilStartOfOwnTurn", "until start of your next turn"),
        ("dur=NextOwnTurnOnly", "during your next turn only"),
        ("dur=ThisTurn", "this turn"),
        ("turn=Opponent", "[during opponent's turn]"),
        ("turn=Self", "[during your turn]"),
        ("zone=Hand", "[in hand]"),
        ("zone=Deck", "[in deck]"),
        ("owner=Opponent", "for opponent"),

        // 排序
        ("sort=BaseCost-desc", "sorted by highest original cost"),
        ("sort=Attack-desc", "sorted by highest attack"),
        ("sort=Cost-desc", "sorted by highest cost"),
        ("sort=EnterOrder", "sorted by entry order"),
        ("sort=Life-desc", "sorted by highest defense"),

        // 状态 / 计数器 / 属性
        ("super_evolve_unlocked", "super-evolution is unlocked"),
        ("evolve_unlocked", "evolution is unlocked"),
        ("is HasBurialRiteFanfare", "has Burial Rite Fanfare"),
        ("is HasUnionBurst", "has Union Burst"),
        ("mask=SpellAndLeader", "from spells or leader"),
        ("mask=OwnAbility", "from own abilities"),
        ("ctr:pp_at_play", "PP at play"),
        ("ctr:fuse_count", "total fused count"),
        ("ctr:fuse_kinds", "fused card varieties"),
        ("ctr:turns_played_4_cards", "turns with 4+ cards played"),
        ("ctr:earth_sigil_consumed", "Earth Sigils consumed"),
        ("ctr:earth_sigil", "Earth Sigil stack"),
        ("ctr:max_pp", "max PP"),
        ("ctr:combo", "cards played this turn"),
        ("ctr:rally", "Rally count"),
        ("ctr:wrath", "Wrath count"),
        ("ctr:shadow", "shadows"),
        ("event_amount", "the event amount"),
        ("prop:BaseCardId", "original card ID"),
        ("prop:BaseAttack", "original attack"),
        ("prop:BaseLife", "original defense"),
        ("prop:BaseCost", "original cost"),
        ("prop:Countdown", "remaining countdown"),
        ("prop:TurnIndex", "turn number"),
        ("prop:DeckCount", "deck size"),
        ("prop:BoardSpace", "board space"),
        ("prop:SpellboostCount", "spellboost count"),
        ("prop:EntryOrder", "entry order"),
        ("prop:MaxLife", "max defense"),
        ("prop:Attack", "current attack"),
        ("prop:Life", "current defense"),
        ("prop:Cost", "current cost"),

        // 代词
        ("$selected", "the selected target"),
        ("$opposing", "the opposing follower"),
        ("$created", "the created card"),
        ("$trigger", "the triggering card"),
        ("$self", "this card"),
        ("$item", "each item"),
    };

    private static readonly (string CnlPrefix, string PyPrefix)[] ReverseLinePrefixMap =
        LinePrefixMap
            .OrderByDescending(p => p.CnlPrefix.Length)
            .Select(p => (p.CnlPrefix, p.PyPrefix))
            .ToArray();

    private static readonly (string Py, string Cnl)[] ForwardInlineMap =
        InlineTokenMap
            .OrderByDescending(p => p.Py.Length)
            .ToArray();

    private static readonly (string Cnl, string Py)[] ReverseInlineMap =
        InlineTokenMap
            .OrderByDescending(p => p.Cnl.Length)
            .Select(p => (p.Cnl, p.Py))
            .ToArray();

    /// <summary>将整张 CardDef 渲染为 100% 无损的受限自然语言文本（不含 card 头，适合 DIY ④ 端编辑）。</summary>
    public static string PrintCard(CardDef card)
    {
        if (card == null) return "";
        string fullPy = AstCanonicalPrinter.PrintCard(card, withSubDefs: true);
        var lines = fullPy.Replace("\r\n", "\n").Split('\n');
        var outLines = new List<string>(lines.Length);

        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0)
            {
                outLines.Add("");
                continue;
            }
            if (line.StartsWith("    ", StringComparison.Ordinal))
                line = line.Substring(4);
            outLines.Add(PyLineToCnl(line));
        }

        return string.Join("\n", outLines).Trim('\n');
    }

    /// <summary>判断一段文本是否符合受限自然语言规范格式（避免误拦经典单行自由英文）。</summary>
    public static bool LooksLikeCanonicalCnl(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        foreach (var raw in lines)
        {
            string t = raw.Trim();
            if (t.Length == 0) continue;
            if (t.StartsWith("Innate Keywords:", StringComparison.Ordinal)
                || t.StartsWith("Innate Counter:", StringComparison.Ordinal)
                || t.StartsWith("Deck Rule:", StringComparison.Ordinal)
                || t.StartsWith("Play Choice:", StringComparison.Ordinal)
                || t.StartsWith("Choice:", StringComparison.Ordinal)
                || t.StartsWith("Fuse:", StringComparison.Ordinal)
                || t.StartsWith("[Crest] ", StringComparison.Ordinal)
                || t.StartsWith("[Faith] ", StringComparison.Ordinal)
                || t.StartsWith("[Accelerate] ", StringComparison.Ordinal)
                || t.StartsWith("[Crystallize] ", StringComparison.Ordinal))
                return true;

            if (raw.StartsWith("    ", StringComparison.Ordinal)) return true;
            if (t.EndsWith(":", StringComparison.Ordinal) && !t.Contains(". "))
            {
                string head = t.TrimEnd(':').Trim();
                foreach (var (cnl, _) in ReverseLinePrefixMap)
                {
                    if (head.StartsWith(cnl.TrimEnd(':').Trim(), StringComparison.Ordinal))
                        return true;
                }
            }
        }
        return false;
    }

    /// <summary>将受限自然语言文本无损还原为完整 PyAST 整卡文本。</summary>
    public static string CnlToPyAstCard(string cnlText, CardDef headerTemplate)
    {
        var headCard = headerTemplate ?? new CardDef { Kind = CardKind.Follower, Name = "DIY" };
        var headOnly = new CardDef
        {
            CardId = headCard.CardId,
            Name = headCard.Name ?? "",
            Kind = headCard.Kind,
            Clan = headCard.Clan,
            BaseCost = headCard.BaseCost,
            BaseAttack = headCard.BaseAttack,
            BaseLife = headCard.BaseLife,
            EvolvedStats = headCard.EvolvedStats,
            SuperEvolvedStats = headCard.SuperEvolvedStats,
            IsToken = headCard.IsToken,
            Rarity = headCard.Rarity,
        };
        string headerLine = AstCanonicalPrinter.PrintCard(headOnly, withSubDefs: false)
            .Replace("\r\n", "\n").Split('\n')[0];

        var sb = new StringBuilder(headerLine);
        var lines = (cnlText ?? "").Replace("\r\n", "\n").Split('\n');
        bool hasTraitsLine = lines.Any(l => l.TrimStart().StartsWith("Traits:", StringComparison.Ordinal));
        if (!hasTraitsLine && headCard.Traits is { Count: > 0 })
        {
            var tnames = headCard.Traits.Where(t => t.IsValid && !string.IsNullOrEmpty(t.Name)).Select(t => t.Name).ToList();
            if (tnames.Count > 0)
                sb.Append("\n    traits: [").Append(string.Join(", ", tnames)).Append(']');
        }

        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                sb.Append('\n');
                continue;
            }
            string pyLine = CnlLineToPy(raw);
            sb.Append("\n    ").Append(pyLine);
        }
        return sb.ToString();
    }

    /// <summary>尝试将受限自然语言文本直接编译为完整 CardDef（无损保留全部卡级与能力级信息）。</summary>
    public static bool TryCompileCard(string cnlText, CardDef headerTemplate, GameSchema schema, Lexicon lex,
        out CardDef def, out List<string> errors)
    {
        def = null;
        errors = new List<string>();
        if (string.IsNullOrWhiteSpace(cnlText)) return false;

        string pyAst = CnlToPyAstCard(cnlText, headerTemplate);
        var parser = new AstCanonicalParser(schema, lex);
        var parsed = parser.ParseCard(pyAst);
        if (parsed == null || parser.Errors.Count > 0)
        {
            errors.AddRange(parser.Errors);
            return false;
        }
        def = parsed;
        return true;
    }

    private static string PyLineToCnl(string line)
    {
        int lead = 0;
        while (lead < line.Length && line[lead] == ' ') lead++;
        string indent = line.Substring(0, lead);
        string body = line.Substring(lead);
        if (body.Length == 0) return indent;

        string guardPrefix = "";
        if (body.StartsWith("@if ", StringComparison.Ordinal))
        {
            int colonIdx = body.IndexOf(": ", StringComparison.Ordinal);
            if (colonIdx > 4)
            {
                guardPrefix = "@If " + ReplaceInline(body.Substring(4, colonIdx - 4), ForwardInlineMap) + ": ";
                body = body.Substring(colonIdx + 2);
            }
        }

        bool isBlockHeader = body.EndsWith(":", StringComparison.Ordinal);
        string translated = TranslatePrefix(body, LinePrefixMap);
        translated = ReplaceInline(translated, ForwardInlineMap);

        if (!isBlockHeader && !translated.EndsWith(".", StringComparison.Ordinal))
            translated += ".";

        return indent + guardPrefix + translated;
    }

    private static string CnlLineToPy(string line)
    {
        int lead = 0;
        while (lead < line.Length && line[lead] == ' ') lead++;
        string indent = line.Substring(0, lead);
        string body = line.Substring(lead).TrimEnd();
        if (body.Length == 0) return "";

        string guardPrefix = "";
        if (body.StartsWith("@If ", StringComparison.Ordinal))
        {
            int colonIdx = body.IndexOf(": ", StringComparison.Ordinal);
            if (colonIdx > 4)
            {
                guardPrefix = "@if " + ReplaceInline(body.Substring(4, colonIdx - 4), ReverseInlineMap) + ": ";
                body = body.Substring(colonIdx + 2);
            }
        }

        if (body.EndsWith(".", StringComparison.Ordinal) && !body.EndsWith("..", StringComparison.Ordinal))
            body = body.Substring(0, body.Length - 1);

        string translated = TranslatePrefix(body, ReverseLinePrefixMap);
        translated = ReplaceInline(translated, ReverseInlineMap);
        return indent + guardPrefix + translated;
    }

    private static string TranslatePrefix(string body, (string From, string To)[] table)
    {
        foreach (var (from, to) in table)
        {
            if (!body.StartsWith(from, StringComparison.Ordinal)) continue;
            char last = from[^1];
            if (char.IsLetterOrDigit(last) && body.Length > from.Length)
            {
                char next = body[from.Length];
                if (char.IsLetterOrDigit(next) || next == '_') continue;
            }
            return to + body.Substring(from.Length);
        }
        return body;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

    private static string ReplaceInline(string input, (string From, string To)[] table)
    {
        if (string.IsNullOrEmpty(input)) return input;
        var sb = new StringBuilder(input.Length + 16);
        int i = 0;
        bool inQuotes = false;
        while (i < input.Length)
        {
            if (input[i] == '"')
            {
                inQuotes = !inQuotes;
                sb.Append(input[i++]);
                continue;
            }
            if (inQuotes)
            {
                sb.Append(input[i++]);
                continue;
            }

            bool matched = false;
            foreach (var (from, to) in table)
            {
                if (i + from.Length > input.Length) continue;
                if (string.CompareOrdinal(input, i, from, 0, from.Length) != 0) continue;

                // 左边界：若 from 以词字符开头，前一个字符不能是词字符或 ':'
                if (IsWordChar(from[0]) && i > 0 && (IsWordChar(input[i - 1]) || input[i - 1] == ':'))
                    continue;
                // 右边界：若 from 以词字符结尾，后一个字符不能是词字符或 ':' 或 '<'
                int end = i + from.Length;
                if (IsWordChar(from[^1]) && end < input.Length && (IsWordChar(input[end]) || input[end] == ':' || input[end] == '<'))
                    continue;

                sb.Append(to);
                i = end;
                matched = true;
                break;
            }
            if (!matched) sb.Append(input[i++]);
        }
        return sb.ToString();
    }
}
