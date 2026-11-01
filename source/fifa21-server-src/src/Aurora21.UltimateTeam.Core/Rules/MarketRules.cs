using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Aurora21.UltimateTeam.Core.Helpers;

namespace Aurora21.UltimateTeam.Core.Rules;

public sealed class RatingPriceBand
{
    public required long FromRating { get; set; }
    public required long Maximum { get; set; }
}

public sealed class PriceBoundRules
{
    public required long Minimum { get; set; }
    public required long SpecialMinimum { get; set; }
    public required List<RatingPriceBand> MaximumByRating { get; set; }
    public required long DefaultMaximum { get; set; }
    public required long SpecialMaximumFloor { get; set; }

    /// <summary>The highest maximum a special card can have.</summary>
    public required long SpecialMaximumCap { get; set; }
}

public sealed class BidIncrementBand
{
    public required long Below { get; set; }
    public required long Step { get; set; }
}

public sealed class FairValueBand
{
    public required long BelowRating { get; set; }
    public required long FromRating { get; set; }
    public required double Base { get; set; }
    public required double PerRating { get; set; }
    public required double PerRatingSquared { get; set; }
}

/// <summary>A fair value from a rating up (to the next entry's rating).</summary>
public sealed class FairValueStep
{
    public required long FromRating { get; set; }
    public required long Value { get; set; }
}

/// <summary>
/// An AI listing's reference price: a table by rating (byRating, monotonic; the phase 1 economy) or, when the table is
/// empty, the older formula bands.
/// </summary>
public sealed class FairValueRules : IJsonOnDeserialized
{
    public List<FairValueBand> Bands { get; set; } = new();
    public List<FairValueStep> ByRating { get; set; } = new();
    public required double SpecialMultiplier { get; set; }
    public required double SpecialRareflagDivisor { get; set; }
    public required double JitterMinimum { get; set; }
    public required int JitterSteps { get; set; }

    /// <summary>A base card's value at this rating, before rarity and jitter.</summary>
    public long BaseValue(long rating)
    {
        if (ByRating.Count > 0)
        {
            return (ByRating.LastOrDefault(step => rating >= step.FromRating) ?? ByRating[0]).Value;
        }
        var band = Bands.FirstOrDefault(entry => rating < entry.BelowRating) ?? Bands[^1];
        var steps = rating - band.FromRating;
        return (long)(band.Base + band.PerRating * steps + band.PerRatingSquared * steps * steps);
    }

    public void OnDeserialized()
    {
        if (ByRating.Count == 0 && Bands.Count == 0)
        {
            throw new InvalidDataException("rules/market.json fairValue needs byRating or bands.");
        }
        if (ByRating.Zip(ByRating.Skip(1)).Any(pair => pair.Second.FromRating <= pair.First.FromRating || pair.Second.Value < pair.First.Value))
        {
            throw new InvalidDataException("rules/market.json fairValue.byRating must rise in fromRating and never fall in value.");
        }
    }
}

/// <summary>From <see cref="From"/> on, AI listings carry no card rated above <see cref="MaxRating"/>.</summary>
public sealed class FactorRange
{
    public required double Minimum { get; set; }
    public required double Maximum { get; set; }
}

public sealed class LongRange
{
    public required long Minimum { get; set; }
    public required long Maximum { get; set; }
}

/// <summary>A share of AI listings priced apart from the usual factors: bargains under the fair value, or overpriced listings.</summary>
public sealed class AiPriceOutlier
{
    public required string Name { get; set; }
    public required double Share { get; set; }
    public required FactorRange StartingBidFactor { get; set; }
    public required FactorRange BuyNowFactor { get; set; }
}

/// <summary>One AI listing length and its relative weight among the lengths.</summary>
public sealed class WeightedDuration
{
    public required long Seconds { get; set; }
    public required double Weight { get; set; }
}

/// <summary>rules/market.json aiListings.listingWeights: a card's share of new AI listings by its kind (silver from 65, gold from 75).</summary>
public sealed class AiListingWeights
{
    public required double Bronze { get; set; }
    public required double Silver { get; set; }
    public required double Gold { get; set; }
    public required double GoldRare { get; set; }
    public required double Special { get; set; }

    public double For(long rating, long rareflag, bool special) =>
        special ? Special : rating >= 75 ? (rareflag == 1 ? GoldRare : Gold) : rating >= 65 ? Silver : Bronze;
}

public sealed class AiListingRules : IJsonOnDeserialized
{
    public required int Target { get; set; }
    public required int MaxTarget { get; set; }
    public required int MaxPerTopUp { get; set; }
    public required FactorRange StartingBidFactor { get; set; }
    public required FactorRange BuyNowFactor { get; set; }

    /// <summary>Listings priced outside the usual factors, each drawn by its share; the rest use the usual factors.</summary>
    public required List<AiPriceOutlier> PriceOutliers { get; set; }

    /// <summary>The lengths a new AI listing is drawn from, by weight.</summary>
    public required List<WeightedDuration> Durations { get; set; }

    /// <summary>How long after it ends a finished AI listing nobody bid on or watches is deleted.</summary>
    public required long PurgeAfterSeconds { get; set; }
    public required int PurgePerPass { get; set; }
    public required string SellerNamePrefix { get; set; }
    public required LongRange SellerNumber { get; set; }
    public required long PreviewItemIdBase { get; set; }
    public required long PreviewItemIdSpan { get; set; }

    /// <summary>
    /// The rarities an AI listing offers whatever their promo: base and competition base cards (revised D2). Any other special
    /// card is listed once its promo has first gone live.
    /// </summary>
    public required HashSet<long> Rareflags { get; set; }

    /// <summary>How often a card is listed against the others: more for the cards players search for most.</summary>
    public required AiListingWeights ListingWeights { get; set; }

    /// <summary>A new listing's length, drawn by weight.</summary>
    public long DrawDuration(GameRandom random) =>
        random.WeightedChoice(Durations, Durations.Select(duration => duration.Weight).ToList()).Seconds;

    /// <summary>The mean length of a new listing: the AI keeps target listings live by listing target / mean a second.</summary>
    public double MeanDurationSeconds => Durations.Sum(duration => duration.Seconds * duration.Weight) / Durations.Sum(duration => duration.Weight);

    /// <summary>A new listing's start and Buy Now factors: an outlier's, by its share, otherwise the usual ones.</summary>
    public (FactorRange StartingBid, FactorRange BuyNow) DrawPriceFactors(GameRandom random)
    {
        var roll = random.NextDouble();
        foreach (var outlier in PriceOutliers)
        {
            if (roll < outlier.Share)
            {
                return (outlier.StartingBidFactor, outlier.BuyNowFactor);
            }
            roll -= outlier.Share;
        }
        return (StartingBidFactor, BuyNowFactor);
    }

    /// <summary>The lowest starting-bid factor any AI listing can draw.</summary>
    public double LowestStartingBidFactor => PriceOutliers.Select(outlier => outlier.StartingBidFactor.Minimum).Append(StartingBidFactor.Minimum).Min();

    public void OnDeserialized()
    {
        if (Rareflags.Count == 0)
        {
            throw new InvalidDataException("rules/market.json aiListings needs rareflags.");
        }
        if (new[] { ListingWeights.Bronze, ListingWeights.Silver, ListingWeights.Gold, ListingWeights.GoldRare, ListingWeights.Special }
            .Any(weight => !(weight >= 0) || !double.IsFinite(weight)))
        {
            throw new InvalidDataException("rules/market.json aiListings.listingWeights are numbers from 0.");
        }
        if (Durations.Count == 0 || Durations.Any(duration => duration.Seconds <= 0 || !(duration.Weight > 0) || !double.IsFinite(duration.Weight))
            || PurgeAfterSeconds < 0 || PurgePerPass < 0)
        {
            throw new InvalidDataException("rules/market.json aiListings needs durations with positive seconds and weights, and a nonnegative purge.");
        }
        static bool Valid(FactorRange range) => range.Minimum > 0 && range.Minimum <= range.Maximum && double.IsFinite(range.Maximum);
        if (!Valid(StartingBidFactor) || !Valid(BuyNowFactor)
            || PriceOutliers.Any(outlier => !(outlier.Share >= 0) || !Valid(outlier.StartingBidFactor) || !Valid(outlier.BuyNowFactor))
            || !(PriceOutliers.Sum(outlier => outlier.Share) <= 1))
        {
            throw new InvalidDataException("rules/market.json aiListings needs positive price factors with minimum <= maximum, and priceOutliers shares from 0 that add up to at most 1.");
        }
    }
}

/// <summary>One kind of promo for pricing: those whose code is one of <see cref="Codes"/>, starts with one of <see cref="CodePrefixes"/>, or is an Icon tier.</summary>
public sealed class PromoPriceKind
{
    public required string Name { get; set; }
    public List<string> Codes { get; set; } = [];
    public List<string> CodePrefixes { get; set; } = [];
    public bool IconTiers { get; set; }
    public required double LaunchMultiple { get; set; }
    public required double HoldDays { get; set; }

    public bool Matches(string code, bool iconTier) =>
        (IconTiers && iconTier) || Codes.Contains(code) || CodePrefixes.Any(prefix => code.StartsWith(prefix, StringComparison.Ordinal));
}

/// <summary>
/// rules/market.json promoPricing (owner, 2026-10-28; multiples are defaults of 2026-10-29): a promo card's value is its settled
/// value times a launch premium that halves every halfLifeDays from the day its promo first went live, after a kind's holdDays.
/// </summary>
public sealed class PromoPricingRules : IJsonOnDeserialized
{
    public required double HalfLifeDays { get; set; }
    public required double LaunchMultiple { get; set; }
    public required List<PromoPriceKind> Kinds { get; set; }

    /// <summary>The kind a promo is priced as: the first that matches, else null for the default launch multiple.</summary>
    public PromoPriceKind? KindOf(string code, bool iconTier) => Kinds.FirstOrDefault(kind => kind.Matches(code, iconTier));

    /// <summary>
    /// The value multiple <paramref name="days"/> after the promo first went live: the launch multiple through the hold, then
    /// <c>1 + (launch - 1) * 2^(-(days - hold) / halfLife)</c>. 1 before its launch counts, which is never listed anyway.
    /// </summary>
    public double Factor(string code, bool iconTier, double days)
    {
        var kind = KindOf(code, iconTier);
        var (launch, hold) = kind is null ? (LaunchMultiple, 0.0) : (kind.LaunchMultiple, kind.HoldDays);
        if (days < 0)
        {
            return 1;
        }
        return 1 + (launch - 1) * Math.Pow(2, -Math.Max(0, days - hold) / HalfLifeDays);
    }

    public void OnDeserialized()
    {
        if (!(HalfLifeDays > 0) || !(LaunchMultiple >= 1) || Kinds.Any(kind => !(kind.LaunchMultiple >= 1) || !(kind.HoldDays >= 0)))
        {
            throw new InvalidDataException("rules/market.json promoPricing needs a positive halfLifeDays, and launch multiples from 1 and holdDays from 0.");
        }
    }
}

/// <summary>
/// rules/market.json aiBidders: rival bids on AI listings near their end (see its _aiBiddersComment). Whether a listing draws them
/// and how high they go are fixed per listing, from its trade id.
/// </summary>
public sealed class AiBidderRules : IJsonOnDeserialized
{
    public required double Share { get; set; }
    public required long WindowSeconds { get; set; }
    public required double PeakChance { get; set; }
    public required double RivalChance { get; set; }
    public required FactorRange CeilingFactor { get; set; }
    public required int MaxBidsPerPass { get; set; }

    /// <summary>Whether AI bidders act at all.</summary>
    public bool Enabled => Share > 0 && MaxBidsPerPass > 0 && PeakChance > 0;

    /// <summary>
    /// A listing's AI bidders, fixed by its trade id: null when it draws none, else the highest bid they place as a share of the
    /// card's fair value.
    /// </summary>
    public double? CeilingFor(long tradeId)
    {
        var random = GameRandom.Seeded("market-ai-bidders", tradeId);
        if (random.NextDouble() >= Share)
        {
            return null;
        }
        return CeilingFactor.Minimum + random.NextDouble() * (CeilingFactor.Maximum - CeilingFactor.Minimum);
    }

    /// <summary>The chance of the next AI bid in a pass with <paramref name="secondsLeft"/> to go: 0 before the window, rising to peakChance.</summary>
    public double ChanceAt(long secondsLeft, bool aiLeads)
    {
        if (secondsLeft > WindowSeconds || WindowSeconds <= 0)
        {
            return 0;
        }
        var chance = PeakChance * (1 - Math.Max(0, secondsLeft) / (double)WindowSeconds);
        return aiLeads ? chance * RivalChance : chance;
    }

    public void OnDeserialized()
    {
        if (!(Share is >= 0 and <= 1) || WindowSeconds < 0 || !(PeakChance is >= 0 and <= 1) || !(RivalChance is >= 0 and <= 1)
            || MaxBidsPerPass < 0 || !(CeilingFactor.Minimum > 0) || !(CeilingFactor.Minimum <= CeilingFactor.Maximum) || !double.IsFinite(CeilingFactor.Maximum))
        {
            throw new InvalidDataException("rules/market.json aiBidders needs share, peakChance and rivalChance from 0 to 1, a nonnegative window and maxBidsPerPass, and a positive ceilingFactor with minimum <= maximum.");
        }
    }
}

/// <summary>
/// rules/market.json aiBuyers: AI buyers of players' listings priced near value, the market's one source of new coins, bounded a
/// UTC day server-wide and per club (see its _aiBuyersComment).
/// </summary>
public sealed class AiBuyerRules : IJsonOnDeserialized
{
    public required long DailyCoinCap { get; set; }
    public required long ClubDailyCoinCap { get; set; }
    public required double MaxPriceFactor { get; set; }
    public required double FullChanceFactor { get; set; }
    public required double BuyChancePerHour { get; set; }
    public required long MinListedSeconds { get; set; }
    public required int MaxBuysPerPass { get; set; }

    /// <summary>Whether AI buyers act at all.</summary>
    public bool Enabled => DailyCoinCap > 0 && ClubDailyCoinCap > 0 && MaxBuysPerPass > 0 && BuyChancePerHour > 0;

    /// <summary>
    /// The chance an AI buyer takes a listing in one pass of <paramref name="passSeconds"/>, with its Buy Now at
    /// <paramref name="priceFactor"/> times the card's value: the hourly chance at or below fullChanceFactor, falling to 0 at
    /// maxPriceFactor.
    /// </summary>
    public double ChanceFor(double priceFactor, long passSeconds)
    {
        if (!(priceFactor <= MaxPriceFactor))
        {
            return 0;
        }
        var scale = priceFactor <= FullChanceFactor ? 1 : (MaxPriceFactor - priceFactor) / (MaxPriceFactor - FullChanceFactor);
        var hourly = BuyChancePerHour * scale;
        return 1 - Math.Pow(1 - hourly, passSeconds / 3600.0);
    }

    public void OnDeserialized()
    {
        if (DailyCoinCap < 0 || ClubDailyCoinCap < 0 || MinListedSeconds < 0 || MaxBuysPerPass < 0 || !(BuyChancePerHour is >= 0 and <= 1)
            || !(FullChanceFactor > 0) || !(FullChanceFactor < MaxPriceFactor) || !double.IsFinite(MaxPriceFactor))
        {
            throw new InvalidDataException("rules/market.json aiBuyers needs nonnegative caps, minListedSeconds and maxBuysPerPass, buyChancePerHour from 0 to 1, and 0 < fullChanceFactor < maxPriceFactor.");
        }
    }
}

public sealed class ListingRules
{
    public required long DefaultDurationSeconds { get; set; }
    public required long MinimumDurationSeconds { get; set; }
    public required long MaximumDurationSeconds { get; set; }

    /// <summary>FUT's listing durations, shortest first.</summary>
    public required List<long> Durations { get; set; }
    public required long MaxAuctionsAllowed { get; set; }
    /// <summary>A bid leaves at least this long on the clock; 0 never extends a listing.</summary>
    public required long BidExtensionSeconds { get; set; }
    public required long SellerEstablishedDaysBefore { get; set; }
    public required long SellerPublicIdBase { get; set; }
    public required long SellerPublicIdSpan { get; set; }
    public required string DefaultSellerName { get; set; }
    public required int MaxSellerNameLength { get; set; }
    public required int SearchPageSize { get; set; }
    public required int MaxSearchPageSize { get; set; }
    /// <summary>A search counts its matches up to this many (or one past its page): the total FIFA is sent stops there.</summary>
    public required int SearchTotalLimit { get; set; }
    public required long SlowSearchMilliseconds { get; set; }
    /// <summary>How long the hub's whole-market active listing count is reused before it is counted again; 0 always counts.</summary>
    public required long ActiveCountCacheMilliseconds { get; set; }
    public required int WatchlistPageSize { get; set; }
    public required int MaxWatchlistPageSize { get; set; }
}

/// <summary>rules/market.json: listing price bounds, bid steps, AI seller listings and listing limits.</summary>
public sealed class MarketRules
{
    public required int MaintenanceIntervalSeconds { get; set; }
    public required PriceBoundRules PriceBounds { get; set; }
    public required List<BidIncrementBand> BidIncrements { get; set; }
    public required long DefaultBidIncrement { get; set; }
    public required FairValueRules FairValue { get; set; }
    public required AiListingRules AiListings { get; set; }
    public required AiBidderRules AiBidders { get; set; }
    public required AiBuyerRules AiBuyers { get; set; }
    public required PromoPricingRules PromoPricing { get; set; }
    public required ListingRules Listings { get; set; }

    /// <summary>The share of a sale's price the seller does not receive: coins deleted from the economy (PLAN 4.1).</summary>
    public required long SellerTaxPercent { get; set; }

    /// <summary>What the seller of a sale at <paramref name="price"/> receives: the price less the tax, rounded in the seller's disfavour.</summary>
    public long SellerProceeds(long price)
    {
        price = Math.Max(0, price);
        return price - (price * SellerTaxPercent + 99) / 100;
    }

    /// <summary>The listing price range of a card with this rating and rarity.</summary>
    public (long Minimum, long Maximum) BoundsFor(long rating, bool special)
    {
        var bounds = PriceBounds;
        var maximum = bounds.MaximumByRating.FirstOrDefault(band => rating >= band.FromRating)?.Maximum ?? bounds.DefaultMaximum;
        return special
            ? (SnapUp(bounds.SpecialMinimum), SnapDown(Math.Min(Math.Max(maximum, bounds.SpecialMaximumFloor), bounds.SpecialMaximumCap)))
            : (SnapUp(bounds.Minimum), SnapDown(maximum));
    }

    public long BidIncrement(long price)
    {
        price = Math.Max(0, price);
        return BidIncrements.FirstOrDefault(band => price < band.Below)?.Step ?? DefaultBidIncrement;
    }

    /// <summary>True when <paramref name="price"/> is a price FIFA's own price picker can produce: a multiple of its band's step.</summary>
    public bool IsOnGrid(long price) => price > 0 && price % BidIncrement(price) == 0;

    /// <summary>The smallest grid price at or above <paramref name="price"/> (a price below 1 becomes the first step).</summary>
    public long SnapUp(long price)
    {
        price = Math.Max(1, price);
        var step = BidIncrement(price);
        return (price + step - 1) / step * step;
    }

    /// <summary>The largest grid price at or below <paramref name="price"/>, never below the first step.</summary>
    public long SnapDown(long price)
    {
        price = Math.Max(1, price);
        var step = BidIncrement(price);
        return Math.Max(BidIncrement(1), price / step * step);
    }

    /// <summary>A card's stable reference price for AI listings, within its bounds.</summary>
    public long FairValueFor(long resourceId, long rating, long rareflag, bool special)
    {
        var rules = FairValue;
        rating = Math.Max(1, rating);
        var value = rules.BaseValue(rating);
        if (special)
        {
            value = (long)(value * (rules.SpecialMultiplier + Math.Min(Math.Max(0, rareflag), 100) / rules.SpecialRareflagDivisor));
        }
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(resourceId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var seed = ((uint)hash[0] << 24) | ((uint)hash[1] << 16) | ((uint)hash[2] << 8) | hash[3];
        value = (long)(value * (rules.JitterMinimum + seed % (uint)rules.JitterSteps / 100.0));
        var (low, high) = BoundsFor(rating, special);
        return Math.Clamp(value, low, high);
    }
}
