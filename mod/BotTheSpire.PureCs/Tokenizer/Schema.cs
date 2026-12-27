namespace BotTheSpire.PureCs.Tokenizer;

/// <summary>
/// Wire protocol constants & enums matching server/spire_lite/schema.py and tokenize.py 1:1.
/// </summary>
public static class Schema
{
    public const int FrameMagic = 0x424F5053; // "SPOB"
    public const int HeaderLen = 16;
    public const int GlobalLen = 64;
    public const int NTables = 16;
    public const int DirStride = 5;
    public const int Word = 4;

    public const int GlobalWord0 = HeaderLen;                        // 16 (byte 64)
    public const int DirWord0 = GlobalWord0 + GlobalLen;             // 80 (byte 320)
    public const int DataWord0 = DirWord0 + NTables * DirStride;     // 160 (byte 640)

    public const int ForecastTable = 16;
    public const int TurnTable = 17;
    public const int FoeTable = 18;
    public const int RouteTable = 19;
    public const int StructRefWireTable = 20;
    public const int PubRunWireTable = 21;
    public const int PubCardMetaWireTable = 22;
    public const int PubFoePassiveWireTable = 23;
    public const int PubCardRowExtraWireTable = 24;
    public const int PubMapNodeOddsWireTable = 25;
    public const int PubParentMenuWireTable = 26;

    // Internal table slots in the tokenizer (matches tokenize.py _FORECAST.._PPM)
    public const int SlotForecast = 16;
    public const int SlotTurn = 17;
    public const int SlotFoe = 18;
    public const int SlotRoute = 19;
    public const int SlotAhead = 20;
    public const int SlotStructRef = 21;
    public const int SlotPubRun = 22;
    public const int SlotPubCardMeta = 23;
    public const int SlotPubFoePassive = 24;
    public const int SlotPubCardRowExtra = 25;
    public const int SlotPubMapNodeOdds = 26;
    public const int SlotPubParentMenu = 27;
    public const int MaxInternalTables = 28;

    public const int ForecastNCols = 17;
    public const int TurnNCols = 11;
    public const int FoeNCols = 5;
    public const int RouteNCols = 12;
    public const int AheadSlots = 30;
    public const int StructRefNCols = 7;
    public const int PubRunNCols = 12;
    public const int PubCardMetaNCols = 13;
    public const int PubFoePassiveNCols = 5;
    public const int PubCardRowExtraNCols = 6;
    public const int PubMapNodeOddsNCols = 7;
    public const int PubParentMenuNCols = 8;

    public static readonly int[] BaseNCols =
    {
        32, 25, 8, 16, 10, 10, 9, 7, 5, 3, 6, 2, 14, 6, 6, 7
    };

    public static readonly int[] AllNCols =
    {
        32, 25, 8, 16, 10, 10, 9, 7, 5, 3, 6, 2, 14, 6, 6, 7,
        ForecastNCols, TurnNCols, FoeNCols, RouteNCols, AheadSlots,
        StructRefNCols, PubRunNCols, PubCardMetaNCols, PubFoePassiveNCols,
        PubCardRowExtraNCols, PubMapNodeOddsNCols, PubParentMenuNCols
    };

    public static readonly int[] PubV2WireTables = { 21, 22, 23, 24, 25, 26 };
    public static readonly int[] PubV2NCols = { 12, 13, 5, 6, 7, 8 };

    public const int StaticLevels = 4;
    public const int HistoryRows = 5;
    public const int HistoryStats = 32;

    public static int HistoryWidth(int rawWidth) => HistoryRows * (1 + rawWidth) + HistoryStats;

    // Header indices
    public const int HMagic = 0;
    public const int HMsgType = 2;
    public const int HStepId = 6;
    public const int HFrameBytes = 7;
    public const int HNTables = 8;
    public const int HFlags = 10;
    public const int HNActions = 12;

    // Global indices
    public const int GKind = 0;
    public const int GKindSub = 1;
    public const int GNSeats = 2;
    public const int GViewMode = 3;
    public const int GActingSeat = 5;
    public const int GAscension = 6;
    public const int GGameMode = 7;
    public const int GActIndex = 8;
    public const int GActId = 9;
    public const int GActFloor = 10;
    public const int GTotalFloor = 11;
    public const int GMapRows = 12;
    public const int GCurRow = 13;
    public const int GCurCol = 14;
    public const int GRoomType = 15;
    public const int GBossEncounter = 16;
    public const int GSecondBossEncounter = 17;
    public const int GAncientEvent = 18;
    public const int GInCombat = 19;
    public const int GCombatRound = 20;
    public const int GCombatSide = 21;
    public const int GPlayerPhase = 22;
    public const int GPromptKey = 24;
    public const int GPromptSourceCat = 25;
    public const int GPromptSourceId = 26;
    public const int GSelMin = 27;
    public const int GSelMax = 28;
    public const int GSelCount = 29;
    public const int GSelFlags = 30;
    public const int GEventId = 31;
    public const int GEventPageKey = 32;
    public const int GEventFlags = 33;
    public const int GRestFlags = 34;
    public const int GRewardFlags = 35;
    public const int GShopFlags = 36;
    public const int GTreasurePhase = 37;
    public const int GCardRewardFlags = 38;
    public const int GBundleFlags = 39;
    public const int GConfirmKey = 40;
    public const int GCrystalDivinations = 41;
    public const int GCrystalTool = 42;
    public const int GPlayersAlive = 43;
    public const int GCombatsWon = 44;
    public const int GElitesWon = 45;
    public const int GBossesWon = 46;
    public const int GLastWonRoomType = 47;
    public const int GLastWonTotalFloor = 48;
    public const int GSeatScreen0 = 52;
    public const int GSeatStatus0 = 56;

    // Table indices
    public const int TSeats = 0;
    public const int TCards = 1;
    public const int TVars = 2;
    public const int TCreatures = 3;
    public const int TPowers = 4;
    public const int TIntents = 5;
    public const int TRelics = 6;
    public const int TPotions = 7;
    public const int TOrbs = 8;
    public const int TArrows = 9;
    public const int TMapNodes = 10;
    public const int TMapEdges = 11;
    public const int TOptions = 12;
    public const int TRefs = 13;
    public const int TCells = 14;
    public const int TActions = 15;

    // Key column indices
    public const int SeatSeat = 0, SeatCharId = 1, SeatCreatureRow = 2;
    public const int CardZone = 0, CardSeat = 1, CardPos = 2, CardCount = 3, CardId = 4, CardUpgrade = 5, CardLinkRow = 22, CardAux = 23;
    public const int VarOwnerTable = 0, VarOwnerRow = 1, VarTargetRow = 2;
    public const int CreKind = 0, CreModelId = 3, CreHp = 4, CrePoisonNext = 15;
    public const int PowOwnerRow = 0, PowId = 1, PowApplierRow = 5;
    public const int IntOwnerRow = 0;
    public const int RelId = 3;
    public const int PotId = 3;
    public const int MapNodeRow = 0, MapNodePointType = 2, MapNodeFlags = 5;
    public const int MapEdgeFrom = 0, MapEdgeTo = 1;
    public const int OptKind = 0, OptKeyId = 3, OptFlags = 4, OptRefTable = 7, OptRefRow = 8;
    public const int RefOwnerTable = 0, RefOwnerRow = 1, RefCategory = 2, RefVocabId = 3, RefEntTable = 4, RefEntRow = 5;
    public const int ActVerb = 0, ActSeat = 1, ActSrcTable = 2, ActSrcRow = 3, ActTgtRow = 4, ActAux = 5;

    // Trailer owner columns
    public const int ForecastOwnerRow = 0;
    public const int TurnOwnerRow = 0;
    public const int FoeOwnerRow = 0;
    public const int RouteOwnerRow = 0, RouteRowsToBoss = 1;
    public const int StructRefOwnerTable = 0, StructRefOwnerRow = 1;
    public const int PubCardMetaOwnerTable = 0, PubCardMetaOwnerRow = 1;
    public const int PubFoePassiveOwnerRow = 0;
    public const int PubCardRowExtraOwnerCardRow = 0;
    public const int PubMapNodeOddsOwnerMapNodeRow = 0;

    // Protocol enum values
    public const int KindMap = 1;
    public const int ZoneChoice = 7;
    public const int ZoneOffer = 8;
    public const int CreaturePlayer = 1;
    public const int OptionRest = 2;
    public const int MapFlagQuest = 1 << 0;
    public const int MapFlagBoss = (1 << 1) | (1 << 2);

    public static readonly int[] AheadPairs = { 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 }; // RouteCol.REST_DIST .. N_UNKNOWN
    public static readonly string[] AheadTypes = { "Monster", "Elite", "RestSite", "Shop", "Treasure", "Unknown" };
}

public enum Ent : byte
{
    Pad = 0,
    Global = 1,
    Decision = 2,
    Seat = 3,
    Card = 4,
    Creature = 5,
    Relic = 6,
    Potion = 7,
    Orb = 8,
    Arrow = 9,
    MapNode = 10,
    Option = 11,
    Cell = 12,
    Power = 13,
    Intent = 14,
    Ref = 15,
    Var = 16,
    EdgeOut = 17,
    EdgeIn = 18,
    Action = 19,
    Forecast = 20,
    Turn = 21,
    Foe = 22,
    Route = 23,
    Ahead = 24,
    StructRef = 25,
    PubRun = 26,
    PubCardMeta = 27,
    PubFoePassive = 28,
    PubCardRowExtra = 29,
    PubMapNodeOdds = 30,
    PubParentMenu = 31,
}
