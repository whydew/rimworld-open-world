using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> Trade()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var w = Find.CurrentMap.GetComponent<Window>();
            var group = w.map.mapPawns.FreeColonistsSpawned.ToList();
            var town = Destinations.Current.Entries.First(d => d.Settlement?.Visitable == true && d.Settlement.CanTradeNow &&
                d.Settlement.Faction != Faction.OfEmpire && !GlobalGrid.Current.IsPolar(d.Chunk.z));
            Windows.Relocate(w, town.Chunk);
            yield return () => !Loading.Busy;
            w = group[0].Map.GetComponent<Window>();
            var trader = w.map.mapPawns.AllPawnsSpawned.First(p => p.thingIDNumber == town.TraderId);
            foreach (var p in group) Teleport(p, CellFinder.RandomClosewalkCellNear(trader.Position, w.map, 3));
            yield return WindowTicks(30);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var buyer = group.First(p => TownTrade.Visit(p) == town);
            SelfTest.Check(trader.ShouldShowQuestionMark(), "trade: settlement trader marked");
            var silver = ThingMaker.MakeThing(ThingDefOf.Silver);
            silver.stackCount = 500;
            buyer.inventory.innerContainer.TryAdd(silver);
            var options = TownTrade.Options(buyer, town).ToList();
            SelfTest.Info("trade: options " + string.Join(", ", options.Select(o => o.Label)));
            var option = options.First(o => !o.Disabled && o.Label.StartsWith("CommandTrade".Translate(), StringComparison.OrdinalIgnoreCase));
            option.action();
            if (!SelfTest.Check(TradeSession.trader == town.Settlement, "trade: vanilla settlement session opened")) yield break;
            var deal = TradeSession.deal;
            var item = deal.AllTradeables.First(t => !t.IsCurrency && t.ThingDef.category == ThingCategory.Item &&
                t.CountHeldBy(Transactor.Trader) > 0 && t.GetPriceFor(TradeAction.PlayerBuys) is > 1 and < 400);
            int Count(ThingDef def) => group.SelectMany(p => p.inventory.innerContainer).Where(t => t.def == def).Sum(t => t.stackCount);
            int money = Count(ThingDefOf.Silver), stock = Count(item.ThingDef);
            item.AdjustTo(1);
            deal.UpdateCurrencyCount();
            bool ok = deal.TryExecute(out bool traded);
            SelfTest.Check(ok && traded && Count(ThingDefOf.Silver) < money && Count(item.ThingDef) == stock + 1,
                $"trade: silver {money}->{Count(ThingDefOf.Silver)}, {item.ThingDef.defName} {stock}->{Count(item.ThingDef)}");
            Find.WindowStack.WindowOfType<Dialog_Trade>().Close();
        }
    }
}
