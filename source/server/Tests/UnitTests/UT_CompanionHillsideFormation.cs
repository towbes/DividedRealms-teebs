using System;
using System.Data.SQLite;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using DOL.GS;
using NUnit.Framework;

namespace DOL.UnitTests
{
    /// <summary>
    /// Companions hopped on hills while their leader stood still: the formation spot kept the leader's height, the bot
    /// walked up or down to it, was snapped back to the floor on arrival, and was then too far from the spot again.
    /// Reads the installed navmeshes: set OFFLINE_DAOC_NAV_ROOT to runtime/server.
    /// </summary>
    [NonParallelizable, Explicit("Reads the installed navmeshes")]
    public class UT_CompanionHillsideFormation
    {
        private const int ArrivalTolerance = 20; // BotBrain.FollowFormation

        [TestCase(1)]
        [TestCase(100)]
        [TestCase(200)]
        public void SpotsOnSlopes_AreOnTheGroundAndCountAsReached(int regionId)
        {
            string root = Environment.GetEnvironmentVariable("OFFLINE_DAOC_NAV_ROOT");
            Assert.That(root, Is.Not.Null.And.Not.Empty);
            string previous = Environment.CurrentDirectory;
            var region = new Region(new RegionData { Id = (ushort)regionId, Name = "Probe", Description = "Probe", Mobs = [] });
            try
            {
                try
                {
                    NativeLibrary.SetDllImportResolver(typeof(LocalPathfindingMgr).Assembly, (name, _, _) =>
                        name == "lib/Detour" ? NativeLibrary.Load(Path.Combine(root, "lib", "Detour.dll")) : IntPtr.Zero);
                }
                catch (InvalidOperationException) { } // Another case set it.
                Environment.CurrentDirectory = root;
                using (var db = new SQLiteConnection($"Data Source={Path.GetFullPath("../data/world-clean.sqlite3.db")};Read Only=True;Pooling=False;"))
                {
                    db.Open();
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = $"SELECT ZoneID,Name,OffsetX,OffsetY,Width,Height FROM Zones WHERE RegionID={regionId} ORDER BY ZoneID LIMIT 3";
                    using var rows = cmd.ExecuteReader();
                    while (rows.Read())
                    {
                        ushort id = Convert.ToUInt16(rows[0]);
                        var zone = new Zone(region, id, rows.GetString(1), Convert.ToInt32(rows[2]) * 8192, Convert.ToInt32(rows[3]) * 8192,
                            Convert.ToInt32(rows[4]) * 8192, Convert.ToInt32(rows[5]) * 8192, id, false, 0, false, 0, 0, 0, 0, 0) { IsPathfindingEnabled = true };
                        region.Zones.Add(zone);
                        LocalPathfindingMgr.LoadNavMesh(zone);
                    }
                }

                var nav = PathfindingProvider.LocalPathfindingMgr;
                int spots = 0, oldRestarts = 0, newRestarts = 0, notOnGround = 0, fellBack = 0;
                foreach (Zone zone in region.Zones)
                for (int gx = 1; gx < 32; gx++)
                for (int gy = 1; gy < 32; gy++)
                {
                    Vector3 probe = new(zone.XOffset + zone.Width * gx / 32f, zone.YOffset + zone.Height * gy / 32f, 4000);
                    if (nav.GetClosestPoint(zone, probe, 64, 64, 8000, nav.DefaultFilters) is not Vector3 leader ||
                        zone.IsUnderwater((int)leader.X, (int)leader.Y, (int)leader.Z))
                        continue;
                    for (int angle = 0; angle < 360; angle += 45)
                    {
                        float radians = angle * MathF.PI / 180;
                        Vector3 wanted = leader + new Vector3(MathF.Cos(radians) * 120, MathF.Sin(radians) * 120, 0);
                        if (nav.GetMoveAlongSurface(zone, leader, wanted, nav.DefaultFilters) is not Vector3 old)
                            continue;
                        spots++;
                        if (Restarts(nav, zone, old)) oldRestarts++;
                        Vector3 spot = CompanionFollowPolicy.GroundedSpot(nav, zone, leader, wanted, false);
                        if (AutonomousNavigationSurface.MoveAlongGround(nav, zone, leader, wanted) == null) fellBack++;
                        if (Restarts(nav, zone, spot)) newRestarts++;
                        if (nav.GetClosestPoint(zone, spot, 2, 2, 4, nav.DefaultFilters) is not Vector3 floor || Math.Abs(floor.Z - spot.Z) > 2)
                        {
                            notOnGround++;
                            TestContext.Progress.WriteLine($"OFF GROUND zone={zone.ID} leader={leader} spot={spot}");
                        }
                    }
                }
                TestContext.Progress.WriteLine($"HILLSIDE region={regionId} spots={spots} oldRestarts={oldRestarts} newRestarts={newRestarts} notOnGround={notOnGround} fellBack={fellBack}");
                Assert.That(spots, Is.GreaterThan(100));
                Assert.That(oldRestarts, Is.GreaterThan(0), "the terrain must show the old fault");
                Assert.That(newRestarts, Is.Zero);
                // A drop of more than 32 units at a polygon edge has no floor the bot may be snapped to.
                Assert.That(notOnGround, Is.LessThan(spots / 1000 + 1));
            }
            finally
            {
                foreach (Zone zone in region.Zones) LocalPathfindingMgr.UnloadNavMesh(zone);
                Environment.CurrentDirectory = previous;
            }
        }

        /// <summary>The bot reaches the spot, is snapped to the floor as it stops, and is then out of tolerance: it sets off again.</summary>
        private static bool Restarts(IPathfindingMgr nav, Zone zone, Vector3 spot) =>
            AutonomousNavigationSurface.TryFloor(nav, zone, spot, out Vector3 stopped) && Vector3.Distance(stopped, spot) > ArrivalTolerance;
    }
}
