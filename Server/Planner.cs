using System.Collections.Concurrent;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Helpers;
using SPTarkov.Server.Core.Helpers.Traders;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Hideout;
using SPTarkov.Server.Core.Models.Eft.Ragfair;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Commerce;
using SPTarkov.Server.Core.Services.Ragfair;
using SPTarkov.Server.Core.Helpers.Commerce;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Utils;

namespace ShoppingList;

[Injectable(InjectionType.Singleton)]
public sealed class Planner(
    ProfileHelper profileHelper,
    HideoutTable hideoutTable,
    TemplateTable templateTable,
    JsonUtil jsonUtil,
    TradersTable tradersTable,
    GlobalTable globalTable,
    TraderAssortHelper traderAssortHelper,
    TraderHelper traderHelper,
    TraderPurchasePersisterService purchasePersister,
    RagfairOfferService ragfairOfferService,
    RagfairLevelService ragfairLevels,
    HandbookHelper handbookHelper,
    PaymentHelper paymentHelper,
    TraderConfig traderConfig,
    RagfairConfig ragfairConfig,
    HideoutInProgressReader hideoutInProgress,
    BetterFleaFill betterFlea,
    ISptLogger<Planner> logger)
{
    // Quick ticking in the list sends overlapping requests
    private readonly ConcurrentDictionary<MongoId, int> _rarity = new();

    private sealed record Offer(string Source, MongoId Trader, MongoId Id, MongoId Currency, double UnitPrice, double UnitRub, int Available, bool Fir);

    private bool FirBuyable => traderConfig.PurchasesAreFoundInRaid || ragfairConfig.Dynamic.PurchasesAreFoundInRaid;

    public PlanResponse Plan(MongoId sessionId, PlanRequest request)
    {
        var pmc = profileHelper.GetPmcProfile(sessionId) ?? throw new InvalidOperationException("No PMC profile");
        var response = new PlanResponse { FleaUnlocked = pmc.Info?.Level >= globalTable.Configuration.RagFair.MinUserLevel };

        var (firHave, anyHave) = CountStash(pmc);
        var firPool = new Dictionary<MongoId, int>(firHave);
        var nonFirPool = anyHave.ToDictionary(kv => kv.Key, kv => kv.Value - firHave.GetValueOrDefault(kv.Key));

        var donations = hideoutInProgress.GetDonations(sessionId);
        var areaNeeds = new List<(StageRequirement req, Need need)>();
        if (request.Overview)
        {
            foreach (var (area, stage, level) in SelectAreas(pmc, null, all: true))
            {
                var preview = NewAreaPlan(pmc, area, level);
                // Each unticked area previews the stash independently; it reserves no items or purchases.
                var previewFir = new Dictionary<MongoId, int>(firHave);
                var previewNonFir = new Dictionary<MongoId, int>(nonFirPool);
                var donated = donations.GetValueOrDefault(preview.Type);
                foreach (var req in (stage.Requirements ?? []).Where(r => r.Type == "Item").OrderByDescending(r => r.IsSpawnedInSession == true))
                {
                    var need = NewNeed(req, donated);
                    Reserve(need, req.TemplateId, previewFir, previewNonFir);
                    need.Plan = need.Missing == 0 ? "ok" : paymentHelper.IsMoneyTpl(req.TemplateId) ? "money" : "later";
                    preview.Items.Add(need);
                }
                response.AvailableAreas.Add(preview);
            }
        }

        foreach (var (area, stage, level) in SelectAreas(pmc, request.ExcludeAll ? [-1] : request.Areas))
        {
            var plan = NewAreaPlan(pmc, area, level);
            response.Areas.Add(plan);
            var donated = donations.GetValueOrDefault(plan.Type);
            foreach (var req in (stage.Requirements ?? []).Where(r => r.Type == "Item"))
            {
                var need = NewNeed(req, donated);
                plan.Items.Add(need);
                areaNeeds.Add((req, need));
            }
        }

        // FIR requirements first so non-FIR ones only use what is left over
        var toBuy = new Dictionary<MongoId, (int any, int fir)>();
        var firToCraft = new Dictionary<MongoId, int>();
        foreach (var (req, need) in areaNeeds.OrderByDescending(n => n.need.Fir))
        {
            var tpl = req.TemplateId;
            Reserve(need, tpl, firPool, nonFirPool);
            int missing = need.Missing;
            if (missing == 0)
            {
                need.Plan = "ok";
            }
            else if (paymentHelper.IsMoneyTpl(tpl) && !IsForeignCurrency(tpl))
            {
                need.Plan = "money";
            }
            else if (!need.Fir)
            {
                need.Plan = "buy";
                Add(toBuy, tpl, missing, fir: false);
            }
            else if (FirBuyable)
            {
                need.Plan = "buy";
                Add(toBuy, tpl, missing, fir: true);
            }
            else if (request.Crafts)
            {
                firToCraft[tpl] = firToCraft.GetValueOrDefault(tpl) + missing;
            }
            else if (Recipes(pmc, tpl).Count > 0)
            {
                // Nothing is bought for it, but the list still tells it apart from items you can only find
                need.Plan = "craftable";
            }
        }

        var futureLevels = FutureLevels(request, response).ToList();
        if (response.FleaUnlocked && !request.Raid)
        {
            betterFlea.Fill(FleaCandidates(pmc, futureLevels, toBuy.Keys, firToCraft.Keys));
        }

        var offers = new Dictionary<MongoId, List<Offer>>();
        var market = new Market();
        List<Offer> OffersFor(MongoId tpl) => offers.TryGetValue(tpl, out var list) ? list : offers[tpl] = request.Raid ? [] : FindOffers(sessionId, pmc, tpl, response.FleaUnlocked, market);

        foreach (var (tpl, missing) in firToCraft)
        {
            var craft = PlanCraft(pmc, tpl, missing, firPool, nonFirPool, OffersFor);
            foreach (var need in areaNeeds.Select(n => n.need).Where(n => n.Fir && n.Tpl == tpl.ToString() && n.Missing > 0))
            {
                need.Plan = craft is null ? "none" : "craft";
            }

            if (craft is null)
            {
                continue;
            }

            response.Crafts.Add(craft);
            foreach (var ing in craft.Ingredients.Where(i => i.Missing > 0))
            {
                Add(toBuy, new MongoId(ing.Tpl), ing.Missing, fir: false);
            }
        }

        PlanFuture(pmc, futureLevels, response, firPool, nonFirPool, toBuy);

        if (!request.Raid)
        {
            BuildPurchases(response, toBuy, OffersFor, areaNeeds.Select(n => n.need).Concat(response.Crafts.SelectMany(c => c.Ingredients)).Concat(response.Future.SelectMany(a => a.Items)));
            BuyCurrencyForPurchases(response, OffersFor, firPool, nonFirPool, request.Skipped ?? []);
        }

        foreach (var money in Money.GetMoneyTpls())
        {
            response.Money[money.ToString()] = anyHave.GetValueOrDefault(money);
        }

        return response;
    }

    // Everything the plan may look up on the flea: next levels, craft ingredients and later levels
    private IEnumerable<MongoId> FleaCandidates(PmcData pmc, List<(HideoutArea area, Stage stage, int level)> futureLevels, IEnumerable<MongoId> toBuy, IEnumerable<MongoId> toCraft)
    {
        foreach (var tpl in toBuy)
        {
            yield return tpl;
        }

        foreach (var recipe in toCraft.SelectMany(tpl => Recipes(pmc, tpl)))
        {
            foreach (var req in (recipe.Requirements ?? []).Where(q => q.Type is "Item" or "Tool" && q.TemplateId is not null))
            {
                yield return req.TemplateId!.Value;
            }
        }

        foreach (var (_, stage, _) in futureLevels)
        {
            foreach (var req in (stage.Requirements ?? []).Where(r => r.Type == "Item" && !paymentHelper.IsMoneyTpl(r.TemplateId)))
            {
                yield return req.TemplateId;
            }
        }
    }

    // Levels past the next one, up to each area's target
    private IEnumerable<(HideoutArea area, Stage stage, int level)> FutureLevels(PlanRequest request, PlanResponse response)
    {
        foreach (var next in response.Areas)
        {
            int target = request.Targets?.GetValueOrDefault(next.Type) ?? 0;
            var area = hideoutTable.Areas.FirstOrDefault(a => a.Type is { } t && (int)t == next.Type);
            for (int level = next.Level + 1; level <= target && area?.Stages?.GetValueOrDefault(level.ToString()) is { } stage; level++)
            {
                if (IsManualStage(stage)) yield return (area, stage, level);
            }
        }
    }

    // Runs after the next levels and crafts, so the stash goes to the nearest upgrade first
    private void PlanFuture(PmcData pmc, List<(HideoutArea area, Stage stage, int level)> futureLevels, PlanResponse response, Dictionary<MongoId, int> firPool, Dictionary<MongoId, int> nonFirPool,
        Dictionary<MongoId, (int any, int fir)> toBuy)
    {
        foreach (var (area, stage, level) in futureLevels.OrderBy(l => l.level))
        {
            var plan = NewAreaPlan(pmc, area, level);
            foreach (var req in (stage.Requirements ?? []).Where(r => r.Type == "Item"))
            {
                var tpl = req.TemplateId;
                var need = NewNeed(req);
                Reserve(need, tpl, firPool, nonFirPool);
                need.Plan = need.Missing == 0 ? "ok" : paymentHelper.IsMoneyTpl(tpl) && !IsForeignCurrency(tpl) ? "money" : need.Fir && !FirBuyable ? (Recipes(pmc, tpl).Count > 0 ? "craftable" : "none") : "buy";
                if (need.Plan == "buy")
                {
                    Add(toBuy, tpl, need.Missing, need.Fir);
                }

                plan.Items.Add(need);
            }

            response.Future.Add(plan);
        }

        response.Future.Sort((a, b) => a.Type != b.Type ? a.Type.CompareTo(b.Type) : a.Level.CompareTo(b.Level));
    }

    private static bool IsManualStage(Stage stage) => stage.AutoUpgrade != true;

    private static readonly HashSet<string> ForeignCurrencies = [Money.DOLLARS.ToString(), Money.EUROS.ToString()];

    // Dollars and euros: traders sell them for roubles, so they are bought like items
    private static bool IsForeignCurrency(MongoId tpl) => ForeignCurrencies.Contains(tpl.ToString());

    // Items priced in dollars or euros need that currency on hand. What the stash lacks after the upgrades took
    // theirs is bought too, and every currency purchase goes first so the later trades can pay
    private void BuyCurrencyForPurchases(PlanResponse response, Func<MongoId, List<Offer>> offersFor, Dictionary<MongoId, int> firPool, Dictionary<MongoId, int> nonFirPool, List<string> skipped)
    {
        // Unticked items stay in the plan but are not bought, so they need no currency
        var shortfalls = ForeignCurrencies.Select(c => new MongoId(c)).ToDictionary(c => c, c =>
            response.Purchases.Where(p => p.Currency == c.ToString() && !skipped.Contains(p.Tpl)).Sum(p => p.Price) - nonFirPool.GetValueOrDefault(c) - firPool.GetValueOrDefault(c));
        foreach (var (currency, missing) in shortfalls.Where(s => s.Value > 0))
        {
            BuildPurchases(response, new Dictionary<MongoId, (int any, int fir)> { [currency] = ((int)missing, 0) }, offersFor, []);
        }

        // Purchases and operations are paired by index, so they move together
        var pairs = response.Purchases.Zip(response.Operations).OrderBy(p => ForeignCurrencies.Contains(p.First.Tpl) ? 0 : 1).ToList();
        response.Purchases.Clear();
        response.Operations.Clear();
        foreach (var (purchase, operation) in pairs)
        {
            response.Purchases.Add(purchase);
            response.Operations.Add(operation);
        }
    }

    // The Christmas tree stays in the hideout table all year, but the game only shows it while the Christmas event is on
    private const int ChristmasTree = 21;

    private bool OutOfSeason(HideoutArea area) =>
        (int)area.Type == ChristmasTree && globalTable.Configuration?.EventType?.Contains(EventType.Christmas) != true;

    private static int MaxLevel(HideoutArea area) =>
        (area.Stages ?? []).Where(s => IsManualStage(s.Value) && int.TryParse(s.Key, out _)).Select(s => int.Parse(s.Key)).DefaultIfEmpty(0).Max();

    // Area levels and trader loyalty the profile does not have yet; skills are not checked
    private static List<Lock> Locks(PmcData pmc, HideoutArea area, int level)
    {
        var locks = new List<Lock>();
        foreach (var r in area.Stages?.GetValueOrDefault(level.ToString())?.Requirements ?? [])
        {
            if (r.Type == "Area" && AreaLevel(pmc, r.AreaType) < (r.RequiredLevel ?? 0))
            {
                locks.Add(new Lock { Kind = "area", Area = r.AreaType ?? 0, Level = r.RequiredLevel ?? 0 });
            }
            else if (r.Type == "TraderLoyalty" && (pmc.TradersInfo?.GetValueOrDefault(r.TraderId)?.LoyaltyLevel ?? 0) < (r.LoyaltyLevel ?? 0))
            {
                locks.Add(new Lock { Kind = "trader", Trader = r.TraderId.ToString(), Level = r.LoyaltyLevel ?? 0 });
            }
        }

        return locks;
    }

    private static int AreaLevel(PmcData pmc, int? type) => pmc.Hideout?.Areas?.FirstOrDefault(a => (int)a.Type == type)?.Level ?? 0;

    private static AreaPlan NewAreaPlan(PmcData pmc, HideoutArea area, int level)
    {
        var locks = Locks(pmc, area, level);
        return new AreaPlan { Type = (int)area.Type, Level = level, Ready = locks.Count == 0, MaxLevel = MaxLevel(area), Locks = locks };
    }

    private Need NewNeed(StageRequirement req, Dictionary<string, int>? donated = null)
    {
        int required = req.Count ?? 0;
        return new Need
        {
            Tpl = req.TemplateId.ToString(),
            Required = required,
            Donated = Math.Min(required, donated?.GetValueOrDefault(req.TemplateId.ToString()) ?? 0),
            Fir = req.IsSpawnedInSession == true,
            Rarity = Rarity(req.TemplateId),
        };
    }

    // RarityPvE has no typed property, so it is read back from the serialized props
    private int Rarity(MongoId tpl)
    {
        if (_rarity.TryGetValue(tpl, out var known))
        {
            return known;
        }

        int rarity = -1;
        try
        {
            if (templateTable.Items.GetValueOrDefault(tpl)?.Properties is { } props)
            {
                using var doc = System.Text.Json.JsonDocument.Parse(jsonUtil.Serialize(props, props.GetType())!);
                if (doc.RootElement.TryGetProperty("RarityPvE", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    rarity = value.GetString() switch { "Common" => 0, "Rare" => 1, "Superrare" => 2, _ => -1 };
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warning($"[ShoppingList] No rarity for {tpl}: {ex.Message}");
        }

        return _rarity[tpl] = rarity;
    }

    private IEnumerable<(HideoutArea area, Stage stage, int level)> SelectAreas(PmcData pmc, List<int>? wanted, bool all = false)
    {
        foreach (var area in hideoutTable.Areas)
        {
            if (area.IsEnabled == false || OutOfSeason(area))
            {
                continue;
            }

            var profileArea = pmc.Hideout?.Areas?.FirstOrDefault(a => a.Type == area.Type);
            int next = (profileArea?.Level ?? 0) + 1;
            if (area.Stages?.GetValueOrDefault(next.ToString()) is not { } stage || profileArea?.Constructing == true || !IsManualStage(stage))
            {
                continue;
            }

            bool selected = all || (wanted is { Count: > 0 } ? wanted.Contains((int)area.Type) : Locks(pmc, area, next).Count == 0);
            if (selected)
            {
                yield return (area, stage, next);
            }
        }
    }

    // Recipes for the item that the profile can run now: unlocked, station built and at the required level
    private List<HideoutProduction> Recipes(PmcData pmc, MongoId tpl)
    {
        var unlocked = pmc.UnlockedInfo?.UnlockedProductionRecipe ?? [];
        return (hideoutTable.Production.Recipes ?? [])
            .Where(r => r.EndProduct == tpl && r.Continuous != true && r.IsCodeProduction != true && (r.Locked != true || unlocked.Contains(r.Id)))
            .Where(r => AreaLevel(pmc, (int)r.AreaType) > 0)
            .Where(r => (r.Requirements ?? []).Where(q => q.Type == "Area").All(q => AreaLevel(pmc, q.AreaType) >= (q.RequiredLevel ?? 0)))
            .ToList();
    }

    private CraftPlan? PlanCraft(PmcData pmc, MongoId tpl, int missing, Dictionary<MongoId, int> firPool, Dictionary<MongoId, int> nonFirPool, Func<MongoId, List<Offer>> offersFor)
    {
        var candidates = Recipes(pmc, tpl);

        CraftPlan? best = null;
        double bestCost = double.MaxValue;
        foreach (var recipe in candidates)
        {
            int runs = (int)Math.Ceiling(missing / (double)Math.Max(1, recipe.Count));
            var fir = new Dictionary<MongoId, int>(firPool);
            var nonFir = new Dictionary<MongoId, int>(nonFirPool);
            var ingredients = new List<Need>();
            double cost = 0;
            foreach (var req in (recipe.Requirements ?? []).Where(q => q.Type is "Item" or "Tool" && q.TemplateId is not null))
            {
                var ingTpl = req.TemplateId!.Value;
                bool tool = req.Type == "Tool";
                int required = tool ? 1 : (req.Count ?? 1) * runs;
                var need = new Need { Tpl = ingTpl.ToString(), Required = required, Tool = tool };
                Reserve(need, ingTpl, fir, nonFir);
                int left = need.Missing;
                need.Plan = left > 0 ? "buy" : "ok";
                ingredients.Add(need);
                if (left > 0)
                {
                    var cheapest = offersFor(ingTpl).Select(o => o.UnitRub).DefaultIfEmpty(double.MaxValue / 1e6).Min();
                    cost += cheapest * left;
                }
            }

            if (cost < bestCost)
            {
                bestCost = cost;
                best = new CraftPlan { Tpl = tpl.ToString(), Missing = missing, Area = (int)recipe.AreaType, Runs = runs, Ingredients = ingredients };
            }
        }

        if (best is not null)
        {
            // Commit the stash items the chosen recipe uses so later recipes don't count them twice
            foreach (var ing in best.Ingredients)
            {
                var ingTpl = new MongoId(ing.Tpl);
                Take(firPool, ingTpl, Take(nonFirPool, ingTpl, ing.Required));
            }
        }

        return best;
    }

    private void BuildPurchases(PlanResponse response, Dictionary<MongoId, (int any, int fir)> toBuy, Func<MongoId, List<Offer>> offersFor, IEnumerable<Need> needs)
    {
        // tpl -> whether part of it can still be bought
        var unavailable = new Dictionary<string, bool>();
        foreach (var (tpl, (anyCount, firCount)) in toBuy)
        {
            var remaining = new Dictionary<bool, int> { [true] = firCount, [false] = anyCount };
            foreach (var offer in offersFor(tpl).OrderBy(o => o.Source == "trader" ? 0 : 1).ThenBy(o => o.UnitRub))
            {
                // A FIR offer can fill both kinds of need, a plain one only the non-FIR part
                int want = offer.Fir ? remaining[true] + remaining[false] : remaining[false];
                int count = Math.Min(want, offer.Available);
                if (count <= 0)
                {
                    continue;
                }

                int fromFir = offer.Fir ? Math.Min(count, remaining[true]) : 0;
                remaining[true] -= fromFir;
                remaining[false] -= count - fromFir;

                long price = (long)Math.Ceiling(offer.UnitPrice * count);
                long rub = (long)Math.Ceiling(offer.UnitRub * count);
                response.Purchases.Add(new Purchase { Tpl = tpl.ToString(), Count = count, Source = offer.Source, Trader = offer.Trader.ToString(), Currency = offer.Currency.ToString(), Price = price, Rub = rub });
                response.Cost[offer.Currency.ToString()] = response.Cost.GetValueOrDefault(offer.Currency.ToString()) + price;

                var payment = new List<Dictionary<string, object>> { new() { ["id"] = offer.Currency.ToString(), ["count"] = price } };
                if (offer.Source == "trader")
                {
                    response.Operations.Add(new()
                    {
                        ["Action"] = "TradingConfirm",
                        ["type"] = "buy_from_trader",
                        ["tid"] = offer.Trader.ToString(),
                        ["item_id"] = offer.Id.ToString(),
                        ["count"] = count,
                        ["scheme_id"] = 0,
                        ["scheme_items"] = payment,
                    });
                }
                else
                {
                    // One offer per request: a single sold-out offer (BetterFlea snipes some at purchase) would fail a whole cart
                    response.Operations.Add(new()
                    {
                        ["Action"] = "RagFairBuyOffer",
                        ["offers"] = new List<Dictionary<string, object>> { new() { ["id"] = offer.Id.ToString(), ["count"] = count, ["items"] = payment } },
                    });
                }
            }

            int left = remaining[true] + remaining[false];
            if (left > 0)
            {
                response.Unavailable.Add(new Need { Tpl = tpl.ToString(), Required = anyCount + firCount, Missing = left, Plan = "unavailable" });
                unavailable[tpl.ToString()] = left < anyCount + firCount;
            }
        }

        foreach (var need in needs.Where(n => n.Plan == "buy" && unavailable.ContainsKey(n.Tpl)))
        {
            need.Plan = unavailable[need.Tpl] ? "partial" : "unavailable";
        }
    }

    // Trader stock, built once per plan: GetAssort rebuilds a trader's whole stock on every call
    private sealed class Market
    {
        public readonly Dictionary<MongoId, (TraderAssort assort, ILookup<MongoId, Item> byTpl, HashSet<string> parents)?> Traders = new();
    }

    private List<Offer> FindOffers(MongoId sessionId, PmcData pmc, MongoId tpl, bool fleaUnlocked, Market market)
    {
        var result = new List<Offer>();
        foreach (var traderId in tradersTable.Keys)
        {
            if (traderId == Traders.FENCE || pmc.TradersInfo?.GetValueOrDefault(traderId) is not { Unlocked: true } info)
            {
                continue;
            }

            try
            {
                if (!market.Traders.TryGetValue(traderId, out var stock))
                {
                    // Null when the trader failed, so it is not retried for every item
                    market.Traders[traderId] = null;
                    var full = traderAssortHelper.GetAssort(sessionId, traderId);
                    market.Traders[traderId] = stock = (full, full.Items.Where(i => i.ParentId == "hideout").ToLookup(i => i.Template),
                        new HashSet<string>(full.Items.Where(i => i.ParentId is not null).Select(i => i.ParentId!)));
                }

                if (stock is not { } found)
                {
                    continue;
                }

                var (assort, byTpl, parents) = found;

                foreach (var item in byTpl[tpl])
                {
                    if (parents.Contains(item.Id.ToString())
                        || assort.LoyalLevelItems.GetValueOrDefault(item.Id, 1) > (info.LoyaltyLevel ?? 1)
                        || assort.BarterScheme.GetValueOrDefault(item.Id)?.FirstOrDefault() is not [{ } pay] || !paymentHelper.IsMoneyTpl(pay.Template) || pay.Template == tpl)
                    {
                        continue;
                    }

                    int available = item.Upd?.UnlimitedCount == true ? 999999 : (int)(item.Upd?.StackObjectsCount ?? 0);
                    if (item.Upd?.BuyRestrictionMax is { } max)
                    {
                        int bought = (int)(purchasePersister.GetProfileTraderPurchase(sessionId, traderId, item.Id.ToString())?.PurchaseCount ?? 0);
                        available = Math.Min(available, (int)traderHelper.GetAccountTypeAdjustedTraderPurchaseLimit(max, pmc.Info?.GameVersion ?? "") - bought);
                    }

                    double unit = pay.Count ?? 0;
                    if (available > 0 && unit > 0)
                    {
                        result.Add(new Offer("trader", traderId, item.Id, pay.Template, unit, handbookHelper.InRoubles(unit, pay.Template), available, traderConfig.PurchasesAreFoundInRaid));
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warning($"[ShoppingList] Skipped trader {traderId}: {ex.Message}");
            }
        }

        if (!fleaUnlocked)
        {
            return result;
        }

        // Trader offers on the flea are the trader stock counted above, sharing its stock and buy limit
        foreach (var offer in (ragfairOfferService.GetOffersOfType(tpl) ?? []).Where(o => o.Items is [_] && !o.IsTraderOffer()))
        {
            // The game locks some items on the flea until a higher level, and the server refuses to sell them before it
            if (ragfairLevels.IsLocked(offer.Items!, pmc.Info?.Level ?? 0, out _))
            {
                continue;
            }

            if (offer.SellInOnePiece == true || offer.Locked == true
                || offer.User.Id == pmc.Id || offer.Quantity <= 0
                || offer.Requirements?.ToList() is not [{ } pay] || !paymentHelper.IsMoneyTpl(pay.TemplateId))
            {
                continue;
            }

            int available = offer.Quantity;
            if (offer.BuyRestrictionMax is { } max)
            {
                available = Math.Min(available, max - (offer.BuyRestrictionCurrent ?? 0));
            }

            double unit = pay.Count ?? 0;
            if (available > 0 && unit > 0)
            {
                result.Add(new Offer("flea", offer.User.Id, offer.Id, pay.TemplateId, unit, handbookHelper.InRoubles(unit, pay.TemplateId), available, ragfairConfig.Dynamic.PurchasesAreFoundInRaid));
            }
        }

        return result;
    }

    private static (Dictionary<MongoId, int> fir, Dictionary<MongoId, int> any) CountStash(PmcData pmc)
    {
        var items = pmc.Inventory?.Items ?? [];
        var stashId = pmc.Inventory?.Stash?.ToString();
        var children = items.Where(i => i.ParentId is not null).ToLookup(i => i.ParentId!);
        var fir = new Dictionary<MongoId, int>();
        var any = new Dictionary<MongoId, int>();

        var stack = new Stack<string>();
        if (stashId is not null)
        {
            stack.Push(stashId);
        }

        while (stack.Count > 0)
        {
            foreach (var item in children[stack.Pop()])
            {
                int count = (int)(item.Upd?.StackObjectsCount ?? 1);
                any[item.Template] = any.GetValueOrDefault(item.Template) + count;
                if (item.Upd?.SpawnedInSession == true)
                {
                    fir[item.Template] = fir.GetValueOrDefault(item.Template) + count;
                }

                stack.Push(item.Id.ToString());
            }
        }

        return (fir, any);
    }

    // Covers what was not donated from the stash. Needs that take any item use plain ones first, so FIR ones stay for FIR needs
    private static void Reserve(Need need, MongoId tpl, Dictionary<MongoId, int> firPool, Dictionary<MongoId, int> nonFirPool)
    {
        int count = need.Required - need.Donated;
        need.Missing = Take(firPool, tpl, need.Fir ? count : Take(nonFirPool, tpl, count));
        need.Have = count - need.Missing;
    }

    // Takes up to `count` from the pool and returns what is still missing
    private static int Take(Dictionary<MongoId, int> pool, MongoId tpl, int count)
    {
        int have = pool.GetValueOrDefault(tpl);
        int used = Math.Min(have, count);
        pool[tpl] = have - used;
        return count - used;
    }

    private static void Add(Dictionary<MongoId, (int any, int fir)> map, MongoId tpl, int count, bool fir)
    {
        var current = map.GetValueOrDefault(tpl);
        map[tpl] = fir ? (current.any, current.fir + count) : (current.any + count, current.fir);
    }
}
