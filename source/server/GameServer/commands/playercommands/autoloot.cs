/*
 * DAWN OF LIGHT - The first free open source DAoC server emulator
 * 
 * This program is free software; you can redistribute it and/or
 * modify it under the terms of the GNU General Public License
 * as published by the Free Software Foundation; either version 2
 * of the License, or (at your option) any later version.
 * 
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 * 
 * You should have received a copy of the GNU General Public License
 * along with this program; if not, write to the Free Software
 * Foundation, Inc., 59 Temple Place - Suite 330, Boston, MA  02111-1307, USA.
 *
 */
using DOL.GS.PacketHandler;
using DOL.Language;

namespace DOL.GS.Commands
{
	[CmdAttribute(
		"&autoloot",
		ePrivLevel.Player,
		"Choose what you pick up automatically, alone or in a group",
		"/autoloot (show the current setting)",
		"/autoloot on (everything)",
		"/autoloot upgrades (coins, upgrades and anything that is not gear; other gear stays on the ground)",
		"/autoloot off (nothing)")]
	public class AutolootCommandHandler : AbstractCommandHandler, ICommandHandler
	{
		public void OnCommand(GameClient client, string[] args)
		{
			if (args.Length < 2)
			{
				DisplayMessage(client, Describe(client, PlayerAutoLoot.ModeOf(client.Player)));
				DisplayMessage(client, "Use /autoloot on, /autoloot upgrades or /autoloot off to change it.");
				return;
			}

			if (!PlayerAutoLoot.TryParse(args[1], out eAutoLootMode mode))
			{
				DisplaySyntax(client);
				return;
			}

			bool saved = PlayerAutoLoot.SetMode(client.Player, mode);
			DisplayMessage(client, Describe(client, mode));
			if (!saved)
				DisplayMessage(client, "This could not be saved, so it lasts only until you log out.");
		}

		private static string Describe(GameClient client, eAutoLootMode mode) => mode switch
		{
			eAutoLootMode.Upgrades => "Your autoloot is set to upgrades. You pick up coins, gear that improves on yours and anything that is not gear. Other gear stays on the ground.",
			eAutoLootMode.Off => LanguageMgr.GetTranslation(client.Account.Language, "Scripts.Players.Autoloot.Off"),
			_ => LanguageMgr.GetTranslation(client.Account.Language, "Scripts.Players.Autoloot.On"),
		};
	}
}
