using System;
using System.Collections.Generic;
using System.Linq;
using DOL.Database;
using DOL.GS.ServerRules;
using DOL.Logging;

namespace DOL.GS
{
    public enum eAutoLootMode
    {
        /// <summary>Everything that drops for the player.</summary>
        On,
        /// <summary>Coin, items that are not gear, and gear that improves on what the player wears or carries.</summary>
        Upgrades,
        /// <summary>Nothing.</summary>
        Off,
    }

    /// <summary>
    /// What a real player picks up without asking (/autoloot on | upgrades | off), alone and in a group. It never limits a
    /// pickup by hand. On and off are the character's Autoloot flag; "upgrades" is that flag plus a
    /// DOLCharactersXCustomParam row, so no table changes and an older server simply reads the character as "on".
    /// </summary>
    public static class PlayerAutoLoot
    {
        private static readonly Logger Log = LoggerManager.Create(typeof(PlayerAutoLoot));

        public const string Param = "DividedRealms.AutolootUpgrades";

        /// <summary>The gamebots' own upgrade margin (AutonomousBotEconomy).</summary>
        public const int MinimumUpgradeGain = 8;

        private static readonly eInventorySlot[] ArmourAndJewellery =
        [
            eInventorySlot.HeadArmor, eInventorySlot.HandsArmor, eInventorySlot.FeetArmor, eInventorySlot.TorsoArmor, eInventorySlot.Cloak,
            eInventorySlot.LegsArmor, eInventorySlot.ArmsArmor, eInventorySlot.Jewelry, eInventorySlot.Neck, eInventorySlot.Waist,
            eInventorySlot.LeftBracer, eInventorySlot.RightBracer, eInventorySlot.LeftRing, eInventorySlot.RightRing, eInventorySlot.Mythical,
        ];

        private static readonly eInventorySlot[] Weapons =
            [eInventorySlot.RightHandWeapon, eInventorySlot.LeftHandWeapon, eInventorySlot.TwoHandWeapon, eInventorySlot.DistanceWeapon];

        #region The setting

        public static eAutoLootMode ModeOf(GamePlayer player) =>
            !player.Autoloot ? eAutoLootMode.Off : player.AutolootUpgradesOnly ? eAutoLootMode.Upgrades : eAutoLootMode.On;

        public static bool TryParse(string text, out eAutoLootMode mode)
        {
            switch (text?.ToLowerInvariant())
            {
                case "on": mode = eAutoLootMode.On; return true;
                case "upgrades" or "upgrade": mode = eAutoLootMode.Upgrades; return true;
                case "off": mode = eAutoLootMode.Off; return true;
                default: mode = eAutoLootMode.On; return false;
            }
        }

        /// <summary>Reads the saved "upgrades" row (GamePlayer keeps the answer for the session).</summary>
        public static bool LoadUpgradesOnly(GamePlayer player)
        {
            string id = player.DBCharacter?.ObjectId;
            if (string.IsNullOrEmpty(id))
                return false;
            try
            {
                return Find(id)?.Value == "1";
            }
            catch (Exception exception)
            {
                if (Log.IsWarnEnabled)
                    Log.Warn($"AUTOLOOT could not read the saved mode for {player.Name}", exception);
                return false;
            }
        }

        /// <summary>Changes the mode now and saves it. False when it could not be saved: it then lasts for this session only.</summary>
        public static bool SetMode(GamePlayer player, eAutoLootMode mode)
        {
            player.Autoloot = mode != eAutoLootMode.Off;
            player.AutolootUpgradesOnly = mode == eAutoLootMode.Upgrades;

            string id = player.DBCharacter?.ObjectId;
            if (string.IsNullOrEmpty(id))
                return false;
            try
            {
                string text = mode == eAutoLootMode.Upgrades ? "1" : "0";
                DbCoreCharacterXCustomParam row = Find(id);
                if (row == null)
                    return mode != eAutoLootMode.Upgrades || GameServer.Database.AddObject(new DbCoreCharacterXCustomParam(id, Param, text));
                if (row.Value == text)
                    return true;
                row.Value = text;
                return GameServer.Database.SaveObject(row);
            }
            catch (Exception exception)
            {
                if (Log.IsWarnEnabled)
                    Log.Warn($"AUTOLOOT could not save the mode for {player.Name}", exception);
                return false;
            }
        }

        private static DbCoreCharacterXCustomParam Find(string characterId) =>
            DOLDB<DbCoreCharacterXCustomParam>.SelectObject(
                DB.Column("DOLCharactersObjectId").IsEqualTo(characterId).And(DB.Column("KeyName").IsEqualTo(Param)));

        #endregion

        #region What to pick up

        public static bool Wants(GamePlayer player, DbInventoryItem item) => ModeOf(player) switch
        {
            eAutoLootMode.Off => false,
            eAutoLootMode.Upgrades => !IsOrdinaryGear(item) || IsUpgradeFor(player, item),
            _ => true,
        };

        /// <summary>
        /// Gear the "upgrades" mode may leave behind: worn or wielded, one to a slot, and free to trade and drop. Anything
        /// else (stacks, scrolls, quest pieces, artifacts, bound rewards) is always picked up.
        /// </summary>
        public static bool IsOrdinaryGear(DbInventoryItem item) =>
            item?.Template != null && !item.IsStackable && item is not ArtifactItem && item.IsDropable && item.IsTradable &&
            SlotsOf((eInventorySlot)item.Item_Type).Length > 0;

        /// <summary>
        /// Whether the item improves on what the player wears and on any spare for the same slot in the backpack, weighed for
        /// their class and training (<see cref="BotGearValue"/>, as gamebots do).
        /// </summary>
        public static bool IsUpgradeFor(GamePlayer player, DbInventoryItem item)
        {
            if (player?.Inventory == null || item?.Template == null || item.IsStackable)
                return false;
            try
            {
                var slot = (eInventorySlot)item.Item_Type;
                eInventorySlot[] slots = SlotsOf(slot);
                if (slots.Length == 0 || !CanUse(player, item))
                    return false;

                List<DbInventoryItem> worn = slots.Select(player.Inventory.GetItem).Where(piece => piece != null).ToList();
                // A shield and an off-hand weapon are a choice of style, never an upgrade of one another.
                if (worn.Any(piece => IsShield(piece) != IsShield(item)))
                    return false;
                bool weapon = Weapons.Contains(slot);
                bool unarmed = weapon && Weapons.All(hand => player.Inventory.GetItem(hand) == null);

                BotGearValue.Profile profile = BotGearValue.Profile.For(player);
                DbInventoryItem replaced = worn.Count < slots.Length ? null
                    : worn.OrderBy(piece => BotGearValue.Value(profile, piece, piece)).First();
                List<int> held = worn.Select(piece => BotGearValue.Value(profile, piece, piece)).ToList();
                bool slotOpen = worn.Count == 0 && weapon && !unarmed;
                for (eInventorySlot bag = eInventorySlot.FirstBackpack; bag <= eInventorySlot.LastBackpack; bag++)
                {
                    DbInventoryItem spare = player.Inventory.GetItem(bag);
                    if (spare?.Template != null && !spare.IsStackable && slots.Contains((eInventorySlot)spare.Item_Type) &&
                        IsShield(spare) == IsShield(item) && CanUse(player, spare))
                        held.Add(BotGearValue.Value(profile, spare, replaced));
                }
                // An empty weapon hand beside a wielded weapon was left empty on purpose.
                return !slotOpen && Beats(BotGearValue.Value(profile, item, replaced), held, slots.Length);
            }
            catch (Exception exception)
            {
                if (Log.IsWarnEnabled)
                    Log.Warn($"AUTOLOOT could not appraise {item.Name} for {player.Name}", exception);
                return false;
            }
        }

        /// <summary>What the item is worth to the player on its own, to rank several upgrades for one slot.</summary>
        public static int Worth(GamePlayer player, DbInventoryItem item) =>
            BotGearValue.Value(BotGearValue.Profile.For(player), item, null);

        /// <summary>
        /// True when the player holds fewer pieces than the slots they fill, or the new one beats the weakest piece they
        /// would still use (the second best ring, the best helm) by more than the margin.
        /// </summary>
        public static bool Beats(int newValue, IEnumerable<int> held, int slots)
        {
            int[] best = held.OrderByDescending(value => value).Take(slots).ToArray();
            return best.Length < slots || newValue - best[^1] > MinimumUpgradeGain;
        }

        private static bool CanUse(GamePlayer player, DbInventoryItem item)
        {
            if (item.LevelRequirement > player.Level || !BotWeaponStats.HasFunctionalMeleeStats(item))
                return false;
            if (!string.IsNullOrEmpty(item.AllowedClasses) && !ClassItemRules.Allows(item.AllowedClasses, player.CharacterClass.ID))
                return false;
            // Without the GM pass: a GM may equip everything, so everything would look wearable.
            if (!(GameServer.ServerRules is AbstractServerRules rules
                    ? rules.CheckClassAbilityToUseItem(player, item.Template)
                    : GameServer.ServerRules.CheckAbilityToUseItem(player, item.Template)))
                return false;
            if (!Weapons.Contains((eInventorySlot)item.Item_Type))
                return true;

            // A class may lift many weapons it never trains: only the kinds the player wields or trains count.
            if (Weapons.Select(player.Inventory.GetItem).Any(wielded => wielded != null && wielded.Object_Type == item.Object_Type))
                return true;
            string line = SkillBase.ObjectTypeToSpec((eObjectType)item.Object_Type);
            return !string.IsNullOrEmpty(line) && player.GetBaseSpecLevel(line) > 1;
        }

        private static bool IsShield(DbInventoryItem item) => item.Object_Type == (int)eObjectType.Shield;

        /// <summary>The slots an item of this type can be worn in; empty for anything that is not worn or wielded.</summary>
        public static eInventorySlot[] SlotsOf(eInventorySlot slot) => slot switch
        {
            eInventorySlot.LeftRing or eInventorySlot.RightRing => [eInventorySlot.LeftRing, eInventorySlot.RightRing],
            eInventorySlot.LeftBracer or eInventorySlot.RightBracer => [eInventorySlot.LeftBracer, eInventorySlot.RightBracer],
            _ => ArmourAndJewellery.Contains(slot) || Weapons.Contains(slot) ? [slot] : [],
        };

        #endregion
    }
}
