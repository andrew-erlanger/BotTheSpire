#if WORKSHOP_BUILD
using System;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Enchantments;
#if !STS2_V0111
using MegaCrit.Sts2.Core.Entities.FoolArrows;
#endif
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireHost.Obs.Vocab;

/// <summary>
/// Workshop-build minimal runtime replacement for <c>SpireHost.Obs.Vocab.VocabExport</c>.
/// Exposes only the two static members consumed at runtime by <c>ObsEncoder</c>
/// (<see cref="EnumCategories"/> and <see cref="EventOptionName"/>), keeping export-only
/// <c>SlotNameScan</c> and all <c>System.Reflection.Emit</c> references completely out of
/// Steam Workshop DLLs without modifying vendored <c>HostSrc</c>.
/// </summary>
public static class VocabExport
{
    public static readonly (string Name, Type Type)[] EnumCategories =
    {
        ("CardType", typeof(CardType)), ("CardRarity", typeof(CardRarity)), ("TargetType", typeof(TargetType)),
        ("CardKeyword", typeof(CardKeyword)), ("CardTag", typeof(CardTag)), ("CardCostColor", typeof(CardCostColor)),
        ("PileType", typeof(PileType)), ("UnplayableReason", typeof(UnplayableReason)), ("OrbEvokeType", typeof(OrbEvokeType)),
        ("CardMultiplayerConstraint", typeof(CardMultiplayerConstraint)), ("IntentType", typeof(IntentType)),
        ("PowerType", typeof(PowerType)), ("PowerStackType", typeof(PowerStackType)), ("PowerInstanceType", typeof(PowerInstanceType)),
        ("RelicRarity", typeof(RelicRarity)), ("RelicStatus", typeof(RelicStatus)), ("PotionRarity", typeof(PotionRarity)),
        ("PotionUsage", typeof(PotionUsage)), ("EnchantmentStatus", typeof(EnchantmentStatus)), ("HpDisplay", typeof(HpDisplay)),
        ("CombatSide", typeof(CombatSide)), ("PlayerTurnPhase", typeof(PlayerTurnPhase)), ("MapPointType", typeof(MapPointType)),
        ("MapPointState", typeof(MapPointState)), ("RoomType", typeof(RoomType)), ("RewardType", typeof(RewardType)),
#if STS2_V0111
        ("GameMode", typeof(GameMode)), ("AscensionLevel", typeof(AscensionLevel)),
#else
        ("GameMode", typeof(GameMode)), ("AscensionLevel", typeof(AscensionLevel)), ("ArrowStatus", typeof(ArrowStatus)),
#endif
        ("CrystalSphereItemType", typeof(CrystalSphereItemType)), ("CrystalSphereToolType", typeof(CrystalSphereMinigame.CrystalSphereToolType)),
        ("StaticHoverTip", typeof(StaticHoverTip)),
    };

    public const string RelicOptionKey = "RELIC_OPTION";
    public const string ProceedOptionKey = "PROCEED";
    public const string DialogueSuffix = ".dialogue";

    private static readonly Regex DialogueKey = new Regex(@"^(\w+)\.dialogue\.\d+$", RegexOptions.CultureInvariant);

    public static string EventOptionName(VocabSet v, string textKey, bool offersRelic)
    {
        VocabSet.Category c = v["event_option_key"];
        if (c.Index.ContainsKey(textKey))
        {
            return textKey;
        }
        Match m = DialogueKey.Match(textKey);
        if (m.Success && c.Index.ContainsKey(m.Groups[1].Value + DialogueSuffix))
        {
            return m.Groups[1].Value + DialogueSuffix;
        }
        return offersRelic ? RelicOptionKey : textKey;
    }
}
#endif
