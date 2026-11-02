using Aurora21.UltimateTeam.Core.Helpers.Json;
using Aurora21.UltimateTeam.Core.Catalog;
using Aurora21.UltimateTeam.Core.Helpers;

namespace Aurora21.UltimateTeam.Core.Services.Store;

/// <summary>
/// Named card pools a pack or player pick can draw from (store_packs.resource_pool and a pick group's resource_pool;
/// migration 061, Python server 764ef6e): <c>totw_1_3</c>, the authored weeks 1–3 in-forms,
/// and <c>totw_1_3_red</c>, their FUT Champions red copies. These named reward pools
/// stay fixed when the ordinary promo phase changes. An unknown name is an empty pool.
/// </summary>
public sealed class ResourcePools
{
    public const string TotwOneToThree = "totw_1_3";
    public const string TotwOneToThreeRed = "totw_1_3_red";

    /// <summary>
    /// Anti Revival: the Prime Icon cards, as the catalogue's own prime_icons promo group lists them (migration 076). A pack
    /// naming this pool draws every card from it (<see cref="IsFixedDraw"/>), whatever Icon tier is rotating in the general
    /// draw, so a Prime Icon reward is always a Prime Icon.
    /// </summary>
    public const string PrimeIcons = "prime_icons";

    /// <summary>
    /// Anti Revival: the custom 99 Rageed Icon (resource 251679041, migrations 183-187). It is grant-only, so no ordinary pack,
    /// pick, SBC or Draft offers it; only the "Rageed Card" pack names this pool.
    /// </summary>
    public const string RageedCard = "rageed_card";
    public const long RageedCardResourceId = 251679041;

    /// <summary>
    /// Anti Revival (migration 191): the Flashback cards, as the catalogue's own flashbacks promo group lists them (migration
    /// 076). The Flashback Pack draws from it, so it always gives a Flashback card.
    /// </summary>
    public const string Flashbacks = "flashbacks";

    /// <summary>
    /// Anti Revival (migration 191): the developers' 99 Pro cards (rules/cards.json aquaProCards). They are grant-only, so no
    /// ordinary pack, pick, SBC match or Draft offers them; only the Pro Card Pack names this pool, and that pack is only an
    /// SBC reward.
    /// </summary>
    public const string ProCards = "pro_cards";

    /// <summary>
    /// Anti Revival (migration 195): the custom cards of rules/cards.json customCards.pick, the Custom Cards player pick's
    /// pool (since migration 200 also the design cards, customCards.designs: one pack, owner request 2026-10-28); and <c>custom_card_&lt;resource id&gt;</c>, one customCards.sbc card, the reward pack of that card's SBC. All are
    /// grant-only, so only these pools hand them out.
    /// </summary>
    public const string CustomCards = "custom_cards";
    public const string CustomCardPrefix = "custom_card_";

    /// <summary>
    /// Anti Revival (migration 199): the cards of the owner's two card designs (rules/cards.json customCards.designs), the
    /// Special Designs player pick's pool. Grant-only; their SBC cards (customCards.designSbc) use custom_card_&lt;id&gt;.
    /// </summary>
    public const string CustomDesigns = "custom_designs";

    /// <summary>
    /// Anti Revival (migration 199, owner request 2026-10-27): every gold FUT Champions red card, the pool of the store's Red
    /// Picks pack. Red cards are otherwise reward-only (migration 051); a pick naming this pool is the one store exception.
    /// Since migration 200 (owner, 2026-10-28: the TOTW pack joins it) also every gold Team of the Week card (rareflag 3).
    /// </summary>
    public const string StoreRedPicks = "store_red_picks";

    /// <summary>Anti Revival (migration 199): the Custom Icons (rules/cards.json customCards.icons, and iconsMore since migration 200), the Custom Icons pick's pool.</summary>
    public const string CustomIcons = "custom_icons";

    /// <summary>Pools a pack draws all of its cards from directly, instead of limiting its special slots.</summary>
    public static bool IsFixedDraw(string? name) => name is PrimeIcons or RageedCard or Flashbacks or ProCards or CustomCards or CustomDesigns or CustomIcons
        || name?.StartsWith(CustomCardPrefix, StringComparison.Ordinal) == true;

    private const long TotwRareflag = 3;

    private readonly GameContext _game;
    private sealed record Pools(IReadOnlySet<long> Totw, IReadOnlySet<long> Reds, IReadOnlySet<long> PrimeIcons, IReadOnlySet<long> Flashbacks,
        IReadOnlySet<long> ProCards, IReadOnlySet<long> RedPicks);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ContentSnapshot, Lazy<Pools>> _revisions = new();

    public ResourcePools(GameContext game) => _game = game;

    private Pools At(ContentSnapshot snapshot) => _revisions.GetValue(snapshot, revision => new Lazy<Pools>(() => Build(revision))).Value;

    private static Pools Build(ContentSnapshot snapshot)
    {
        var totw = new long[] { 1, 2, 3 }
            .SelectMany(week => (snapshot.Rules.Totw.Week(week) ?? throw new InvalidDataException($"Missing TOTW week {week}"))
                .Starters.Concat(snapshot.Rules.Totw.Week(week)!.Subs))
            .Select(card => card.ResourceId).Where(id => snapshot.Players.Find(id) is not null && !snapshot.Cards.IsGrantOnly(id)).ToHashSet();
        var reds = totw.Select(id => RedCopyOf(snapshot, id)).OfType<long>()
            .Where(id => IsGoldRed(snapshot, id)).ToHashSet();
        var pro = snapshot.Cards.ProCardIds.Where(id => snapshot.Players.Find(id) is not null).ToHashSet();
        var redPicks = snapshot.Players.Entries.Where(entry => IsGoldRed(snapshot, entry.Key) || entry.Value.Rareflag == TotwRareflag
                && snapshot.Rules.Packs.TierFor(entry.Value.Rating) == "gold" && !snapshot.Cards.IsGrantOnly(entry.Key))
            .Select(entry => entry.Key).ToHashSet();
        return new Pools(totw, reds, PromoGroupCards(snapshot, PrimeIcons), PromoGroupCards(snapshot, Flashbacks), pro, redPicks);
    }

    /// <summary>A promo group's cards (prime_icons, flashbacks) that exist in the player catalogue and may be granted.</summary>
    private static HashSet<long> PromoGroupCards(ContentSnapshot snapshot, string code)
    {
        var promoIds = snapshot.Catalog.Promos.Where(promo => promo.Code == code).Select(promo => promo.PromoId).ToHashSet();
        var definitions = snapshot.Catalog.PromoCards.Where(card => promoIds.Contains(card.PromoId))
            .Select(card => card.PlayerCardDefinitionId).ToHashSet();
        return snapshot.Catalog.Definitions
            .Where(definition => definitions.Contains(definition.DefinitionId) && definition.NativeResourceId is not null)
            .Select(definition => definition.NativeResourceId!.Value.Value)
            .Where(id => snapshot.Players.Find(id) is not null && !snapshot.Cards.IsGrantOnly(id))
            .ToHashSet();
    }

    private static HashSet<long> InCatalog(ContentSnapshot snapshot, IEnumerable<long> ids) =>
        ids.Where(id => snapshot.Players.Find(id) is not null).ToHashSet();

    /// <summary>The custom cards of a pool the owner has not turned off (Anti Revival Tools, Custom Cards).</summary>
    private IEnumerable<long> Enabled(ContentSnapshot? snapshot, IEnumerable<long> ids)
    {
        var disabled = (snapshot ?? _game.Live.Snapshot).Rules.Cards.CustomCards.Disabled;
        return ids.Where(id => !disabled.Contains(id));
    }

    public IReadOnlySet<long> PrimeIconCards() => At(_game.Live.Snapshot).PrimeIcons;

    public IReadOnlySet<long> FlashbackCards() => At(_game.Live.Snapshot).Flashbacks;

    public IReadOnlySet<long> ProCardPool() => At(_game.Live.Snapshot).ProCards;

    /// <summary>Champions rewards use the red card's own rating, not its footballer's base-card tier.</summary>
    public static bool IsGoldRed(ContentSnapshot snapshot, long id) => snapshot.Players.Find(id) is { } meta
        && snapshot.Rules.Cards.FutChampionsRedRareflags.Contains(meta.Rareflag)
        && snapshot.Rules.Packs.TierFor(meta.Rating) == "gold";

    public IReadOnlySet<long> TotwOneToThreeCards => At(_game.Live.Snapshot).Totw;
    public IReadOnlySet<long> TotwOneToThreeRedCards => At(_game.Live.Snapshot).Reds;

    private static bool IsBase(ContentSnapshot snapshot, long id) => snapshot.Players.Find(id) is { } meta && meta.Rating > 0 && !meta.Special
        && meta.Rareflag is 0 or 1 && !snapshot.Cards.IsGrantOnly(id) && !snapshot.Cards.IsAquaPro(id);

    public bool IsBase(long id) => IsBase(_game.Live.Snapshot, id);

    private static long? RedCopyOf(ContentSnapshot snapshot, long informId)
    {
        var inform = snapshot.Players.Find(informId)!;
        var asset = inform.IntOr("assetId", informId, informId);
        for (var index = 0; index < snapshot.Rules.PackOdds.RedRewardRevisions.Count; index++)
        {
            var id = asset + snapshot.Rules.PackOdds.RedRewardRevisions[index] * PlayerCatalog.ResourceRevisionSize;
            if (snapshot.Players.Find(id) is not { } red || !snapshot.Cards.Rules.FutChampionsRedRareflags.Contains(red.Rareflag)) continue;
            if (index == 0 || red.Rating == inform.Rating) return id;
        }
        return null;
    }

    /// <summary>The cards a named pool holds; null when no pool is named.</summary>
    public IReadOnlySet<long>? Named(string? name, ContentSnapshot? snapshot = null)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }
        return name switch
        {
            TotwOneToThree => At(snapshot ?? _game.Live.Snapshot).Totw,
            TotwOneToThreeRed => At(snapshot ?? _game.Live.Snapshot).Reds,
            StoreRedPicks => At(snapshot ?? _game.Live.Snapshot).RedPicks,
            PrimeIcons => At(snapshot ?? _game.Live.Snapshot).PrimeIcons,
            Flashbacks => At(snapshot ?? _game.Live.Snapshot).Flashbacks,
            // Grant-only by design: this pool is how the Pro Card Pack (an SBC reward) hands one out.
            ProCards => At(snapshot ?? _game.Live.Snapshot).ProCards,
            // The card itself, when the catalogue holds it (grant-only cards are meant for exactly this kind of pool).
            RageedCard => (snapshot ?? _game.Live.Snapshot).Players.Find(RageedCardResourceId) is null
                ? new HashSet<long>()
                : new HashSet<long> { RageedCardResourceId },
            CustomCards => InCatalog(snapshot ?? _game.Live.Snapshot, Enabled(snapshot, (snapshot ?? _game.Live.Snapshot).Rules.Cards.CustomCards.Pick
                .Concat((snapshot ?? _game.Live.Snapshot).Rules.Cards.CustomCards.AllDesigns))),
            CustomDesigns => InCatalog(snapshot ?? _game.Live.Snapshot, Enabled(snapshot, (snapshot ?? _game.Live.Snapshot).Rules.Cards.CustomCards.AllDesigns)),
            CustomIcons => InCatalog(snapshot ?? _game.Live.Snapshot, Enabled(snapshot, (snapshot ?? _game.Live.Snapshot).Rules.Cards.CustomCards.IconVersions)),   // migration 208: the Baby / Mid / Prime Icons
            _ when name.StartsWith(CustomCardPrefix, StringComparison.Ordinal)
                && long.TryParse(name.AsSpan(CustomCardPrefix.Length), out var card)
                && (snapshot ?? _game.Live.Snapshot).Rules.Cards.CustomCards.IsSbcReward(card)
                => InCatalog(snapshot ?? _game.Live.Snapshot, [card]),
            _ => new HashSet<long>(),
        };
    }

    /// <summary>
    /// A player pick's pool within its rating range: null when none is named, and ignored (null, <paramref name="ignored"/>
    /// set) when it holds fewer cards than the pick offers.
    /// </summary>
    public IReadOnlySet<long>? ForPick(string? name, long minRating, long maxRating, long choices, out bool ignored)
    {
        ignored = false;
        if (Named(name) is not { } pool)
        {
            return null;
        }
        var inRange = pool.Where(id => _game.Players.Find(id) is { } meta && meta.Rating >= minRating && meta.Rating <= maxRating).ToHashSet();
        ignored = inRange.Count < choices;
        return ignored ? null : inRange;
    }
}
