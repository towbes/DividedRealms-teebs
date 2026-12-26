using System;
using System.Collections.Generic;
using System.Linq;
using DOL.Database;
using DOL.GS;
using NUnit.Framework;

namespace DOL.UnitTests
{
    // /companion sell (owner 2026-12-26): what a companion may sell, what it keeps, and that a confirm sells only what was shown.
    [TestFixture]
    public class UT_CompanionVendor
    {
        private static DbInventoryItem Item(eInventorySlot type, int level = 10, string id = null, string package = null, int maxCount = 1,
            bool tradable = true, bool dropable = true, int levelRequirement = 0) =>
            GameInventoryItem.Create(new DbItemTemplate
            {
                Id_nb = id ?? Guid.NewGuid().ToString(), Name = "piece " + level, Item_Type = (int)type, Object_Type = (int)eObjectType.Magical,
                Level = level, Quality = 95, MaxCount = maxCount, PackSize = 1, MaxCondition = 100, MaxDurability = 100, PackageID = package,
                IsTradable = tradable, IsDropable = dropable, IsPickable = true, Price = 100, LevelRequirement = levelRequirement,
            });

        [Test]
        public void OnlyOrdinaryGearAndJunkMayBeSold()
        {
            const eInventorySlot carried = eInventorySlot.FirstBackpack;
            DbInventoryItem listed = Item(eInventorySlot.Neck);
            listed.OwnerLot = 3;
            Assert.Multiple(() =>
            {
                Assert.That(CompanionVendor.MaySell(Item(eInventorySlot.Neck), 10), Is.True, "ordinary gear");
                Assert.That(CompanionVendor.MaySell(Item(carried, id: "loot_junk_animal_fang_1", package: "OfflineLootFamilies", maxCount: 50), 10), Is.True, "a trophy");
                Assert.That(CompanionVendor.MaySell(null, 10), Is.False);
                Assert.That(CompanionVendor.MaySell(Item(carried, maxCount: 50), 10), Is.False, "potions, arrows and materials stack");
                Assert.That(CompanionVendor.MaySell(Item(carried), 10), Is.False, "not worn: scrolls, stones, quest pieces");
                Assert.That(CompanionVendor.MaySell(Item(eInventorySlot.Neck, tradable: false), 10), Is.False, "bound");
                Assert.That(CompanionVendor.MaySell(Item(eInventorySlot.Neck, dropable: false), 10), Is.False);
                Assert.That(CompanionVendor.MaySell(Item(eInventorySlot.Neck, levelRequirement: 15), 10), Is.False, "it can grow into it");
                Assert.That(CompanionVendor.MaySell(listed, 10), Is.False, "belongs to a house lot");
            });
        }

        [Test]
        public void TheBestPiecePerSlotIsKeptAndTwoRings()
        {
            DbInventoryItem[] necks = [Item(eInventorySlot.Neck, 5), Item(eInventorySlot.Neck, 9), Item(eInventorySlot.Neck, 7)];
            DbInventoryItem[] rings = [Item(eInventorySlot.LeftRing, 4), Item(eInventorySlot.RightRing, 6), Item(eInventorySlot.LeftRing, 8)];
            DbInventoryItem useless = Item(eInventorySlot.Waist, 50);
            List<DbInventoryItem> gear = [.. necks, .. rings, useless];

            List<DbInventoryItem> kept = CompanionVendor.TakeBest(gear, item => item == useless ? null : ((eInventorySlot)item.Item_Type, item.Level));

            Assert.That(kept, Is.EquivalentTo(new[] { necks[1], rings[1], rings[2] }));
            Assert.That(gear, Is.EquivalentTo(new[] { necks[0], necks[2], rings[0], useless }), "the rest may go to the next wearer or be sold");
        }

        [Test]
        public void AConfirmSellsOnlyWhatIsStillWhereThePreviewSawIt()
        {
            var bags = new BotInventory();
            DbInventoryItem sold = Item(eInventorySlot.Neck), worthless = Item(eInventorySlot.Neck), gone = Item(eInventorySlot.Neck),
                worn = Item(eInventorySlot.Neck), looted = Item(eInventorySlot.Neck);
            Assert.That(bags.AddItem(eInventorySlot.FirstBackpack, sold), Is.True);
            Assert.That(bags.AddItem(eInventorySlot.FirstBackpack + 1, worthless), Is.True);
            Assert.That(bags.AddItem(eInventorySlot.FirstBackpack + 2, gone), Is.True);
            Assert.That(bags.AddItem(eInventorySlot.Neck, worn), Is.True);
            DbInventoryItem[] shown = [sold, worthless, gone, worn];
            bags.RemoveItem(gone);
            gone.SlotPosition = (int)eInventorySlot.FirstBackpack + 2;
            Assert.That(bags.AddItem(eInventorySlot.FirstBackpack + 2, looted), Is.True, "new loot in the same place");

            var sales = CompanionVendor.SellFrom(bags, shown, item => item == worthless ? 0 : 50);

            Assert.That(sales, Is.EqualTo(new[] { (sold, 50L) }));
            Assert.That(bags.AllItems, Is.EquivalentTo(new[] { worthless, worn, looted }));
            Assert.That(CompanionVendor.SellFrom(bags, shown, _ => 50).Select(sale => sale.Item), Is.EqualTo(new[] { worthless }), "nothing sells twice");
        }

        [Test]
        public void ALongListSaysWhatItLeavesOut()
        {
            List<string> lines = Enumerable.Repeat(new string('x', 98), 40).ToList();
            List<string> fitted = CompanionVendor.Fit(lines, 1_000);
            Assert.That(fitted, Has.Count.EqualTo(11));
            Assert.That(fitted[^1], Does.Contain("30 more"));
            Assert.That(CompanionVendor.Fit(["short"], 1_000), Has.Count.EqualTo(1));
        }
    }
}
