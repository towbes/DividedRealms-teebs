using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DOL.Database;
using DOL.GS.Keeps;
using DOL.GS.PacketHandler;

namespace DOL.GS
{
    /// <summary>
    /// /companion sell (owner 2026-12-26): an account companion's backpack sold to the merchant its owner has targeted, at
    /// that merchant's price; the coin goes to the owner's shared money. Always two steps: a preview, then "confirm", which
    /// sells what the preview showed and nothing else.
    /// <para>
    /// Only ordinary gear and junk trophies are ever sold. Gear that would improve the companion, its owner or another
    /// companion with them stays: the best piece per slot for each. Nothing worn, bound, stacked (but trophies) or unusual goes.
    /// </para>
    /// </summary>
    public static class CompanionVendor
    {
        private const string PendingProperty = "OfflineDAoC.CompanionSale";
        public const int PreviewLifetimeMs = 120_000;
        private const string JunkPackage = "OfflineLootFamilies";
        private const string JunkPrefix = "loot_junk_";
        /// <summary>The client's text window holds one 2,048 byte packet; the item list stops short of it.</summary>
        public const int WindowCharacters = 1_600;

        public sealed record Kept(DbInventoryItem Item, string For);

        public sealed class Plan
        {
            public GameBot Companion;
            public List<(DbInventoryItem Item, long Copper)> Sell = [];
            public List<Kept> Upgrades = [];
            public long Copper => Sell.Sum(sale => sale.Copper);
        }

        private sealed record Pending(string Target, long Expires, List<Plan> Plans);

        #region What may be sold

        public static bool IsJunk(DbInventoryItem item) =>
            item?.Template != null && item.PackageID == JunkPackage && item.Id_nb?.StartsWith(JunkPrefix, StringComparison.OrdinalIgnoreCase) == true;

        /// <summary>Junk trophies and ordinary gear the companion is high enough for. Everything else is kept without asking.</summary>
        public static bool MaySell(DbInventoryItem item, int level) =>
            item?.Template != null && item.OwnerLot == 0 && item.IsDropable &&
            (IsJunk(item) || PlayerAutoLoot.IsOrdinaryGear(item) && item.LevelRequirement <= level);

        /// <summary>
        /// Takes the best pieces for one wearer out of <paramref name="gear"/>: for each slot, as many as it holds (two rings
        /// or bracers, one of anything else). <paramref name="appraise"/> gives the slot and the gain, or null for no upgrade.
        /// </summary>
        public static List<DbInventoryItem> TakeBest(List<DbInventoryItem> gear, Func<DbInventoryItem, (eInventorySlot Slot, int Gain)?> appraise)
        {
            List<DbInventoryItem> best = gear
                .Select(item => (Item: item, Worth: appraise(item)))
                .Where(entry => entry.Worth != null)
                .GroupBy(entry => PlayerAutoLoot.SlotsOf(entry.Worth.Value.Slot).DefaultIfEmpty(entry.Worth.Value.Slot).First())
                .SelectMany(slot => slot.OrderByDescending(entry => entry.Worth.Value.Gain)
                    .Take(Math.Max(1, PlayerAutoLoot.SlotsOf(slot.Key).Length)))
                .Select(entry => entry.Item).ToList();
            gear.RemoveAll(best.Contains);
            return best;
        }

        private static (eInventorySlot, int)? GainFor(GameBot bot, DbInventoryItem item) =>
            AutonomousBotEconomy.TryGetEquipmentUpgrade(bot, item, out eInventorySlot slot)
                ? (slot, AutonomousBotEconomy.EquipmentGain(bot, item, bot.Inventory.GetItem(slot)))
                : null;

        private static (eInventorySlot, int)? GainFor(GamePlayer player, DbInventoryItem item) =>
            PlayerAutoLoot.IsUpgradeFor(player, item) ? ((eInventorySlot)item.Item_Type, PlayerAutoLoot.Worth(player, item)) : null;

        private static Plan PlanFor(GameBot companion, GamePlayer owner, IReadOnlyList<GameBot> party, Func<DbInventoryItem, long> price)
        {
            var plan = new Plan { Companion = companion };
            var prices = new Dictionary<DbInventoryItem, long>(ReferenceEqualityComparer.Instance);
            for (eInventorySlot slot = eInventorySlot.FirstBackpack; slot <= eInventorySlot.LastBackpack; slot++)
            {
                DbInventoryItem item = companion.Inventory.GetItem(slot);
                if (MaySell(item, companion.Level) && price(item) is > 0 and long copper)
                    prices[item] = copper;
            }

            List<DbInventoryItem> gear = prices.Keys.Where(item => !IsJunk(item)).ToList();
            Keep(companion.Name, item => GainFor(companion, item));
            Keep("you", item => GainFor(owner, item));
            foreach (GameBot other in party.Where(other => other != companion && other.Inventory != null))
                Keep(other.Name, item => GainFor(other, item));

            plan.Sell = prices.Where(entry => IsJunk(entry.Key) || gear.Contains(entry.Key)).Select(entry => (entry.Key, entry.Value)).ToList();
            return plan;

            void Keep(string name, Func<DbInventoryItem, (eInventorySlot, int)?> appraise) =>
                plan.Upgrades.AddRange(TakeBest(gear, appraise).Select(item => new Kept(item, name)));
        }

        #endregion

        #region The command

        public static void Preview(GamePlayer player, string target)
        {
            if (!TryMerchant(player, out Func<DbInventoryItem, long> price) || !TryCompanions(player, target, out List<GameBot> companions))
                return;

            IReadOnlyList<GameBot> party = AccountCompanionManager.ActiveFor(player);
            List<Plan> plans = companions.Select(companion => PlanFor(companion, player, party, price)).ToList();
            player.Out.SendCustomTextWindow("Companion Sale", plans.Count == 1 ? Detail(plans[0]) : Summary(plans));

            int count = plans.Sum(plan => plan.Sell.Count);
            if (count == 0)
            {
                player.TempProperties.RemoveProperty(PendingProperty);
                Say(player, "There is nothing to sell. Upgrades and anything that is not ordinary gear or junk are kept.");
                return;
            }
            player.TempProperties.SetProperty(PendingProperty, new Pending(Key(target), GameLoop.GameLoopTime + PreviewLifetimeMs, plans));
            Say(player, $"{count} item(s) for {Money.GetString(plans.Sum(plan => plan.Copper))}. Nothing is sold yet: " +
                        $"type /companion sell {target} confirm within two minutes.");
        }

        public static void Confirm(GamePlayer player, string target)
        {
            Pending pending = player.TempProperties.GetProperty<Pending>(PendingProperty);
            if (pending == null || pending.Target != Key(target) || pending.Expires < GameLoop.GameLoopTime)
            {
                Say(player, "There is no current list to confirm, so here it is. Nothing has been sold.");
                Preview(player, target);
                return;
            }
            // The list stays valid when no merchant is in reach, so the player can step closer and try again.
            if (!TryMerchant(player, out Func<DbInventoryItem, long> price))
                return;
            player.TempProperties.RemoveProperty(PendingProperty);

            var merchant = (GameNPC)player.TargetObject;
            foreach (Plan plan in pending.Plans)
            {
                GameBot companion = plan.Companion;
                if (!CanSellNow(player, companion))
                {
                    Say(player, $"{companion.Name} is no longer close enough, so it sold nothing.");
                    continue;
                }

                List<(DbInventoryItem Item, long Copper)> sold = SellFrom(companion.Inventory, plan.Sell.Select(sale => sale.Item), price);
                if (sold.Count == 0)
                    continue;
                long copper = sold.Sum(sale => sale.Copper);
                companion.MarkCompanionDirty();
                player.AddMoney(copper, $"{companion.Name} sells {sold.Count} item(s) to {merchant.GetName(0, false)} for {{0}}.",
                    eChatType.CT_Merchant, eChatLoc.CL_SystemWindow);
                foreach ((DbInventoryItem item, _) in sold)
                    InventoryLogging.LogInventoryAction(companion, merchant, eInventoryActionType.Merchant, item.Template, Math.Max(1, item.Count));
                InventoryLogging.LogInventoryAction(merchant, player, eInventoryActionType.Merchant, copper);
                companion.SaveAccountCompanion("sell");
            }
        }

        /// <summary>Removes the listed items that are still in the backpack and still have a price. Returns what was sold.</summary>
        public static List<(DbInventoryItem Item, long Copper)> SellFrom(IGameInventory bags, IEnumerable<DbInventoryItem> items,
            Func<DbInventoryItem, long> price)
        {
            var sold = new List<(DbInventoryItem, long)>();
            foreach (DbInventoryItem item in items)
            {
                var slot = (eInventorySlot)item.SlotPosition;
                // Worn, moved or gone since the preview: not what the player agreed to sell.
                if (slot is < eInventorySlot.FirstBackpack or > eInventorySlot.LastBackpack || !ReferenceEquals(bags.GetItem(slot), item))
                    continue;
                long copper = price(item);
                if (copper > 0 && bags.RemoveItem(item))
                    sold.Add((item, copper));
            }
            return sold;
        }

        private static bool TryMerchant(GamePlayer player, out Func<DbInventoryItem, long> price)
        {
            price = player.TargetObject switch
            {
                GameMithrilMerchant => null,
                GameMerchant merchant => item => merchant.OnPlayerAppraise(player, item, true),
                GameGuardMerchant guard => item => guard.OnPlayerAppraise(player, item, true),
                _ => null,
            };
            if (price == null)
                Say(player, "Target a merchant who buys items first.");
            else if (!player.TargetObject.IsWithinRadius(player, ServerProperties.Properties.WORLD_PICKUP_DISTANCE))
            {
                Say(player, "You are too far away from the merchant.");
                price = null;
            }
            return price != null;
        }

        private static bool TryCompanions(GamePlayer player, string target, out List<GameBot> companions)
        {
            bool all = target.Equals("all", StringComparison.OrdinalIgnoreCase);
            List<GameBot> named = AccountCompanionManager.ActiveFor(player)
                .Where(bot => all || string.Equals(bot.Name, target, StringComparison.OrdinalIgnoreCase)).ToList();
            companions = named.Where(bot => CanSellNow(player, bot)).ToList();
            if (named.Count == 0)
                Say(player, all ? "No companion is with you." : $"{target} is not with you. Summon it with /companion {target} first.");
            foreach (GameBot away in named.Except(companions))
                Say(player, $"{away.Name} is dead or too far away to sell.");
            return companions.Count > 0;
        }

        private static bool CanSellNow(GamePlayer player, GameBot companion) =>
            companion.IsAccountCompanion && companion.Owner == player && companion.IsAlive && companion.Inventory != null &&
            companion.ObjectState is GameObject.eObjectState.Active && companion.IsWithinRadius(player, WorldMgr.VISIBILITY_DISTANCE);

        private static string Key(string target) => target.Trim().ToLowerInvariant();

        private static void Say(GamePlayer player, string text) => player.Out.SendMessage(text, eChatType.CT_System, eChatLoc.CL_SystemWindow);

        #endregion

        #region The window

        private static List<string> Summary(List<Plan> plans)
        {
            var text = new List<string>();
            foreach (Plan plan in plans)
                text.Add($"{plan.Companion.Name}: sells {plan.Sell.Count} for {Money.GetString(plan.Copper)}, keeps {plan.Upgrades.Count} upgrade(s)");
            text.Add("");
            text.Add("To see every item, type /companion sell <name>.");
            return text;
        }

        private static List<string> Detail(Plan plan)
        {
            var text = new List<string>();
            if (plan.Upgrades.Count > 0)
            {
                text.Add($"{plan.Companion.Name} keeps these upgrades:");
                text.AddRange(plan.Upgrades.Select(kept => $"  {Describe(kept.Item)}: for {kept.For}"));
                text.Add("");
            }
            text.Add($"{plan.Companion.Name} would sell {plan.Sell.Count} item(s) for {Money.GetString(plan.Copper)}:");
            text.AddRange(plan.Sell.Select(sale => $"  {Describe(sale.Item)}"));
            return Fit(text, WindowCharacters);
        }

        private static string Describe(DbInventoryItem item) =>
            (item.Count > 1 ? item.Count + " " : string.Empty) + item.Name + (IsJunk(item) ? string.Empty : $" (L{item.Level} Q{item.Quality})");

        /// <summary>Cuts the list where the window would, and says how many lines are missing.</summary>
        public static List<string> Fit(List<string> lines, int characters)
        {
            int used = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                used += Encoding.UTF8.GetByteCount(lines[i]) + 2;
                if (used > characters)
                    return [.. lines.Take(i), $"  ... and {lines.Count - i} more"];
            }
            return lines;
        }

        #endregion
    }
}
