using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using DOL.Database;
using DOL.GS;
using DOL.GS.PlayerClass;
using DOL.GS.ServerRules;
using NUnit.Framework;

namespace DOL.UnitTests
{
    // /autoloot on | upgrades | off (owner 2026-12-26): what a real player picks up without asking, alone and in a group.
    [TestFixture, NonParallelizable]
    public class UT_PlayerAutoLoot
    {
        private sealed class Player : GamePlayer
        {
            private Player() : base(null, null) { }
            public override int X => 0;
            public override int Y => 0;
            public override int Z => 0;
            public override byte Level { get; set; }
            public override eRealm Realm { get; set; }
            public override string Name { get; set; }
            public ICharacterClass TestClass;
            public override ICharacterClass CharacterClass => TestClass;
            public override IList<Specialization> GetSpecList() => [];
            public Dictionary<string, int> Trained;
            public override bool HasAbility(string keyName) => true; // every weapon kind may be lifted; training decides
            public override int GetBaseSpecLevel(string keyName) => Trained.GetValueOrDefault(keyName);
        }

        private sealed class TestServer : GameServer
        {
            protected override IServerRules ServerRulesImpl => new NormalServerRules();
            protected override IObjectDatabase DataBaseImpl => Db;
        }

        public class EmptyDb : DispatchProxy
        {
            protected override object Invoke(MethodInfo method, object[] args)
            {
                Type result = method.ReturnType;
                if (result.IsGenericType && typeof(IEnumerable).IsAssignableFrom(result))
                    return Activator.CreateInstance(typeof(List<>).MakeGenericType(result.GetGenericArguments()[0]));
                return result.IsValueType && result != typeof(void) ? Activator.CreateInstance(result) : null;
            }
        }

        private static readonly IObjectDatabase Db = DispatchProxy.Create<IObjectDatabase, EmptyDb>();
        private GameServer _previous;
        private PetTestLanguageScope _language;

        [SetUp]
        public void SetUp()
        {
            _language = new PetTestLanguageScope();
            _previous = GameServer.Instance;
            GameServer.LoadTestDouble((TestServer)RuntimeHelpers.GetUninitializedObject(typeof(TestServer)));
        }

        [TearDown]
        public void TearDown()
        {
            GameServer.LoadTestDouble(_previous);
            _language.Dispose();
        }

        private static Player NewPlayer(eAutoLootMode mode = eAutoLootMode.Upgrades)
        {
            Player player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            Set(typeof(GameLiving), player, "<TempProperties>k__BackingField", new PropertyCollection());
            Set(typeof(GamePlayer), player, "m_dbCharacter", new DbCoreCharacter { Autoloot = mode != eAutoLootMode.Off });
            player.Level = 20;
            player.Realm = eRealm.Hibernia;
            player.Name = "Tester";
            player.TestClass = new ClassEnchanter();
            player.Trained = [];
            player.AutolootUpgradesOnly = mode == eAutoLootMode.Upgrades;
            player.Inventory = new Bags();
            return player;
        }

        /// <summary>A bare inventory: slots only, nothing saved or sent to a client.</summary>
        private sealed class Bags : GameLivingInventory
        {
            // As GamePlayerInventory: the backpack is a valid place.
            protected override eInventorySlot GetValidInventorySlot(eInventorySlot slot) =>
                slot is >= eInventorySlot.FirstBackpack and <= eInventorySlot.LastBackpack ? slot : base.GetValidInventorySlot(slot);
            public void Put(eInventorySlot slot, DbInventoryItem item) => m_items[slot] = item;
        }

        private static void Set(Type type, object target, string name, object value) =>
            type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);

        private static DbInventoryItem Gear(eInventorySlot slot, int level, eProperty bonus = eProperty.Undefined, int amount = 0,
            eObjectType type = eObjectType.Magical, int maxCount = 1, bool tradable = true) =>
            GameInventoryItem.Create(new DbItemTemplate
            {
                Id_nb = Guid.NewGuid().ToString(), Name = "test piece", Item_Type = (int)slot, Object_Type = (int)type, Level = level,
                Quality = 95, MaxCount = maxCount, PackSize = 1, MaxCondition = 100, Condition = 100, MaxDurability = 100, DPS_AF = 50, SPD_ABS = 30,
                Bonus1Type = (int)bonus, Bonus1 = amount, IsTradable = tradable, IsDropable = true, IsPickable = true,
            });

        private static void Wear(Player player, eInventorySlot slot, DbInventoryItem item) => ((Bags)player.Inventory).Put(slot, item);

        [Test]
        public void EachModeTakesWhatItSays()
        {
            DbInventoryItem worse = Gear(eInventorySlot.Neck, 5), better = Gear(eInventorySlot.Neck, 19);
            Player on = NewPlayer(eAutoLootMode.On), upgrades = NewPlayer(), off = NewPlayer(eAutoLootMode.Off);
            foreach (Player player in new[] { on, upgrades, off })
                Wear(player, eInventorySlot.Neck, Gear(eInventorySlot.Neck, 12));
            Assert.Multiple(() =>
            {
                Assert.That(PlayerAutoLoot.Wants(on, worse), Is.True);
                Assert.That(PlayerAutoLoot.Wants(upgrades, worse), Is.False);
                Assert.That(PlayerAutoLoot.Wants(upgrades, better), Is.True);
                Assert.That(PlayerAutoLoot.Wants(off, better), Is.False);
            });
        }

        [Test]
        public void UpgradesStillTakesWhatIsNotOrdinaryGear()
        {
            Player player = NewPlayer();
            Wear(player, eInventorySlot.Neck, Gear(eInventorySlot.Neck, 20));
            Assert.Multiple(() =>
            {
                Assert.That(PlayerAutoLoot.Wants(player, Gear(eInventorySlot.FirstBackpack, 1, maxCount: 50)), Is.True, "trophies stack");
                Assert.That(PlayerAutoLoot.Wants(player, Gear(eInventorySlot.FirstBackpack, 1)), Is.True, "not worn anywhere");
                Assert.That(PlayerAutoLoot.Wants(player, Gear(eInventorySlot.Neck, 1, tradable: false)), Is.True, "bound to the player");
            });
        }

        [Test]
        public void BonusesCountForTheClass()
        {
            Player caster = NewPlayer();
            Wear(caster, eInventorySlot.Neck, Gear(eInventorySlot.Neck, 15));
            Assert.Multiple(() =>
            {
                Assert.That(PlayerAutoLoot.IsUpgradeFor(caster, Gear(eInventorySlot.Neck, 15, eProperty.Intelligence, 9)), Is.True);
                Assert.That(PlayerAutoLoot.IsUpgradeFor(caster, Gear(eInventorySlot.Neck, 15, eProperty.Strength, 9)), Is.False);
            });
        }

        [Test]
        public void ASpareInTheBackpackCounts()
        {
            Player player = NewPlayer();
            Wear(player, eInventorySlot.Neck, Gear(eInventorySlot.Neck, 10));
            Assert.That(PlayerAutoLoot.IsUpgradeFor(player, Gear(eInventorySlot.Neck, 18)), Is.True);
            Wear(player, eInventorySlot.FirstBackpack, Gear(eInventorySlot.Neck, 18));
            Assert.That(PlayerAutoLoot.IsUpgradeFor(player, Gear(eInventorySlot.Neck, 18)), Is.False, "already carrying one as good");
        }

        [Test]
        public void ARingIsMeasuredAgainstTheSecondBest()
        {
            Player player = NewPlayer();
            Wear(player, eInventorySlot.LeftRing, Gear(eInventorySlot.LeftRing, 18));
            Assert.That(PlayerAutoLoot.IsUpgradeFor(player, Gear(eInventorySlot.LeftRing, 5)), Is.True, "a finger is free");
            Wear(player, eInventorySlot.FirstBackpack, Gear(eInventorySlot.LeftRing, 10));
            Assert.That(PlayerAutoLoot.IsUpgradeFor(player, Gear(eInventorySlot.LeftRing, 5)), Is.False);
            Assert.That(PlayerAutoLoot.IsUpgradeFor(player, Gear(eInventorySlot.LeftRing, 15)), Is.True, "beats the weaker of the two");
        }

        [Test]
        public void OnlyWeaponsThePlayerWieldsOrTrainsCount()
        {
            Player player = NewPlayer();
            Wear(player, eInventorySlot.RightHandWeapon, Gear(eInventorySlot.RightHandWeapon, 8, type: eObjectType.Blades));
            DbInventoryItem club = Gear(eInventorySlot.RightHandWeapon, 18, type: eObjectType.Blunt);
            Assert.That(PlayerAutoLoot.IsUpgradeFor(player, Gear(eInventorySlot.RightHandWeapon, 18, type: eObjectType.Blades)), Is.True);
            Assert.That(PlayerAutoLoot.IsUpgradeFor(player, club), Is.False);
            player.Trained[SkillBase.ObjectTypeToSpec(eObjectType.Blunt)] = 10;
            Assert.That(PlayerAutoLoot.IsUpgradeFor(player, club), Is.True);
        }

        [Test]
        public void AnUnwantedPersonalDropStaysOnTheGroundForThePlayer()
        {
            Player player = NewPlayer();
            Wear(player, eInventorySlot.Neck, Gear(eInventorySlot.Neck, 18));
            WorldInventoryItem drop = new(Gear(eInventorySlot.Neck, 5));
            Assert.That(AbstractServerRules.TryAutoPickUp(drop, [(player, true)]), Is.False);
            Assert.That(drop.IsPersonalTo(player, null, null), Is.True, "they can still take it by hand");
        }

        private static Group GroupOf(Player player)
        {
            Group group = new(player);
            ((List<GameLiving>)typeof(Group).GetField("_groupMembers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(group)).Add(player);
            player.Group = group;
            player.AutoSplitLoot = true;
            player.ObjectState = GameObject.eObjectState.Active;
            return group;
        }

        [Test]
        public void AGroupDropFollowsTheModeToo()
        {
            foreach (eAutoLootMode mode in new[] { eAutoLootMode.Upgrades, eAutoLootMode.Off })
            {
                Player player = NewPlayer(mode);
                Wear(player, eInventorySlot.Neck, Gear(eInventorySlot.Neck, 18));
                Group group = GroupOf(player);
                Assert.That(AbstractServerRules.TryAutoPickUp(new WorldInventoryItem(Gear(eInventorySlot.Neck, 5)), [(group, false)]), Is.False, mode.ToString());
                Assert.That(player.Inventory.GetItem(eInventorySlot.FirstBackpack), Is.Null);
            }
        }

        [Test]
        public void AnItemLeftForAPlayerIsTheirsByHand()
        {
            Player player = NewPlayer();
            Group group = GroupOf(player);
            WorldInventoryItem drop = new(Gear(eInventorySlot.Neck, 5));
            drop.AddOwner(group);
            Assert.That(drop.IsPersonalTo(player, group, null), Is.False);
            drop.LeftFor = player;
            Assert.That(drop.IsPersonalTo(player, group, null), Is.True);
            Assert.That(drop.IsPersonalTo(NewPlayer(), group, null), Is.False);
        }

        [Test]
        public void TheCommandWordsParse()
        {
            Assert.That(PlayerAutoLoot.TryParse("Upgrades", out eAutoLootMode mode) && mode == eAutoLootMode.Upgrades, Is.True);
            Assert.That(PlayerAutoLoot.TryParse("off", out mode) && mode == eAutoLootMode.Off, Is.True);
            Assert.That(PlayerAutoLoot.TryParse("maybe", out _), Is.False);
        }
    }
}
