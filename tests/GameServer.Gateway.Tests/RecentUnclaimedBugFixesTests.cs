using GameServer.Core;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;
using GameServer.Data.Terrain.Generation;
using GameServer.Modules.Atlas;
using GameServer.Modules.Incursion;

namespace GameServer.Gateway.Tests;

[Collection("Gateway")]
public sealed class RecentUnclaimedBugFixesTests
{
    [Fact]
    public void Gold_quest_rewards_credit_account_gold_and_atlas_watchstone_slots_reveal_corner_bosses()
    {
        // #1734: GoldCoin quest rewards credit account gold atomically and never land in inventory.
        TestEnvironment.OpenOwnSaves("recent-bugs-gold-atlas");
        try
        {
            var catalog = Program.Items;
            var goldType = catalog.Find("Metadata/Items/Currency/GoldCoin")!;
            string character = "GoldReward" + Guid.NewGuid().ToString("N");
            var items = PlayerInventories.For(character, catalog);
            foreach (var starter in items.Items(PlayerInventories.MainInventory).ToArray())
                items.Remove(PlayerInventories.MainInventory, starter.Id);
            var stash = AccountStash.For(character, catalog);
            var reward = ItemCatalog.Create(goldType) with { StackSize = 2000 };

            uint? total = QuestRewardCatalog.ClaimGold(character, null, null, items, reward, stash,
                leagueFlag: 733, leagueFlags: stash, reclaimable: false);
            Assert.Equal(2000u, total);
            Assert.Equal(2000u, stash.Gold);
            Assert.Contains(733, stash.LeagueQuestFlags);
            Assert.Empty(items.Items(PlayerInventories.MainInventory));
            // Re-claiming the same offer is refused atomically.
            Assert.Null(QuestRewardCatalog.ClaimGold(character, null, null, items, reward, stash,
                leagueFlag: 733, leagueFlags: stash, reclaimable: false));
            Assert.Equal(2000u, stash.Gold);
        }
        finally
        {
            TestEnvironment.ReleaseOwnSaves();
        }

        // #1769: WatchstoneSlotNodes stay clear on an empty Atlas, but reveal in mask 0 (+0xd030) without
        // polluting the bonus mask (+0xd070) when their voidstone is socketed, an adjacent map completes, or
        // progression unlocks them.
        AtlasProgress.LoadAtlasProgressData();
        Assert.Equal(4, AtlasProgress.WatchstoneSlotNodes.Count);
        var mavenSlot = AtlasProgress.WatchstoneSlotNodes.Single(n => n.Slot == 0);
        var tangledSlot = AtlasProgress.WatchstoneSlotNodes.Single(n => n.Slot == 2);

        static bool HasRevealedBit(byte[] pkt, int row) => (pkt[7 + row / 8] & (1 << (row & 7))) != 0;
        static bool HasBonusBit(byte[] pkt, int row) => (pkt[7 + 22 + row / 8] & (1 << (row & 7))) != 0;

        byte[] empty = AtlasProgress.FullMessage(new HashSet<string>(), new HashSet<string>());
        Assert.False(HasRevealedBit(empty, mavenSlot.Row));
        Assert.False(HasRevealedBit(empty, tangledSlot.Row));

        byte mavenMask = AtlasProgress.VoidstoneMask(new HashSet<int> { 0 });
        byte[] withStone = AtlasProgress.FullMessage(new HashSet<string>(), new HashSet<string>(), voidstones: mavenMask);
        Assert.True(HasRevealedBit(withStone, mavenSlot.Row));
        Assert.False(HasBonusBit(withStone, mavenSlot.Row));
        Assert.False(HasRevealedBit(withStone, tangledSlot.Row));

        var adjacentToTangled = AtlasProgress.Maps.First(n => tangledSlot.Connections.Contains(n.Row));
        byte[] withAdjacent = AtlasProgress.FullMessage(new HashSet<string> { adjacentToTangled.Id }, new HashSet<string>());
        Assert.True(HasRevealedBit(withAdjacent, tangledSlot.Row));
        Assert.False(HasBonusBit(withAdjacent, tangledSlot.Row));

        byte[] withExtra = AtlasProgress.FullMessage(new HashSet<string>(), new HashSet<string>(),
            extraRevealedRows: new HashSet<int> { tangledSlot.Row });
        Assert.True(HasRevealedBit(withExtra, tangledSlot.Row));
        Assert.False(HasBonusBit(withExtra, tangledSlot.Row));
    }

    [Fact]
    public async Task Recent_mana_spent_scales_indigon_and_related_stats_and_ordinary_corpses_expire()
    {
        // #1790: per-200 mana spent recently stats (Indigon spell damage capped at 2000% + skill cost scaling,
        // generic damage per 200, Arcane Capacitor Arcane Surge effect capped at 50%, and 200-mana curse effect).
        using var fixture = new TriggeredSummonTests.Fixture();
        var player = fixture.Player;
        player.PlayerLife = 2000;
        player.Pools = player.Pools with { Mana = 4000 };
        player.PlayerMana = 4000;

        var items = Game.ItemsOf(player);
        var hubris = Program.Items.Find("Metadata/Items/Armours/Helmets/HelmetInt9")!;
        var spellMod = Program.Items.Mods.ById("SpellDamagePer200ManaSpentRecentlyUnique__1__")!;
        var costMod = Program.Items.Mods.ById("ManaCostPer200ManaSpentRecentlyUnique__1")!;
        items.Add(PlayerInventories.Helmet, 0, 0, ItemCatalog.Create(hubris) with
        {
            Rarity = ItemRarity.Unique,
            Identified = true,
            Mods =
            [
                new ItemMod(ModSection.Explicit, spellMod.Hash, [25]),
                new ItemMod(ModSection.Explicit, costMod.Hash, [60]),
            ],
        });

        double now = Game.ResourceEffectsTime(player);
        // Below 200 mana: no stack yet; curse_effect_+%_if_200_mana_spent_recently fails.
        player.RecentEvents.RecordAmount(StatConditions.SpentMana, now, 199);
        var before = Game.CharacterPlayerStats(player);
        Assert.Equal(0, before.GetValueOrDefault(Stat.SpellDamagePlusPct));
        Assert.Equal(0, before.GetValueOrDefault(Stat.BaseCostPlusPct));
        var lowSubject = new StatConditions.Subject(Amounts: new Dictionary<string, long> { [StatConditions.SpentMana] = 199 });
        Assert.Equal(StatConditions.State.Fails, StatConditions.Of("curse_effect_+%_if_200_mana_spent_recently", lowSubject));
        Assert.Equal(0, StatConditions.ApplyRecentAmount("arcane_surge_effect_+%_per_200_mana_spent_recently_up_to_50%", 10, lowSubject));

        // Spend 401 more (600 total -> 3 stacks): +75% spell damage, +180% skill cost (BaseCostPlusPct),
        // +30% Arcane Surge effect, and curse_effect_+%_if_200_mana_spent_recently holds & folds to curse_effect_+%.
        player.RecentEvents.RecordAmount(StatConditions.SpentMana, now, 401);
        var mid = Game.CharacterPlayerStats(player);
        Assert.Equal(75, mid.GetValueOrDefault(Stat.SpellDamagePlusPct));
        Assert.Equal(180, mid.GetValueOrDefault(Stat.BaseCostPlusPct));
        var midSubject = new StatConditions.Subject(Amounts: new Dictionary<string, long> { [StatConditions.SpentMana] = 600 });
        var curseState = StatConditions.Of("curse_effect_+%_if_200_mana_spent_recently", midSubject);
        Assert.Equal(StatConditions.State.Holds, curseState);
        Assert.Equal(15, StatConditions.Counted("curse_effect_+%_if_200_mana_spent_recently", 15, curseState, midSubject,
            Program.Stats.Has, out var curseTargets));
        Assert.Equal(["curse_effect_+%"], curseTargets);
        Assert.Equal(30, StatConditions.ApplyRecentAmount("arcane_surge_effect_+%_per_200_mana_spent_recently_up_to_50%", 10, midSubject));

        // Spend 20,000 more (20,600 total -> 103 stacks): Indigon spell damage caps at 2000%, Arcane Surge caps at 50%,
        // while Indigon skill cost continues scaling uncapped.
        player.RecentEvents.RecordAmount(StatConditions.SpentMana, now, 20000);
        var capped = Game.CharacterPlayerStats(player);
        Assert.Equal(2000, capped.GetValueOrDefault(Stat.SpellDamagePlusPct));
        Assert.Equal(103 * 60, capped.GetValueOrDefault(Stat.BaseCostPlusPct));
        var highSubject = new StatConditions.Subject(Amounts: new Dictionary<string, long> { [StatConditions.SpentMana] = 20600 });
        Assert.Equal(50, StatConditions.ApplyRecentAmount("arcane_surge_effect_+%_per_200_mana_spent_recently_up_to_50%", 10, highSubject));

        // #1138: Ordinary hostile corpses expire after OrdinaryCorpseLifetimeSeconds, leaving scripted, hidden,
        // minion, and created corpses untouched.
        var ordinary = new SpawnedMonster("zombie", new(110, 100, 1), 30, 5, 100) { Dead = true, Life = 0 };
        var scripted = new SpawnedMonster("scripted", new(112, 100, 1), 30, 5, 100) { Dead = true, Life = 0, Scripted = true };
        var hidden = new SpawnedMonster("hidden", new(114, 100, 1), 30, 5, 100) { Dead = true, Life = 0, WorldHidden = true };
        var minion = new SpawnedMonster("minion", new(116, 100, 1), 30, 5, 100) { Dead = true, Life = 0, Hostile = false, OwnerId = player.Id };
        var desecrated = new SpawnedMonster("desecrated", new(118, 100, 1), 30, 5, 100) { Dead = true, Life = 0, CreatedAsCorpse = true };
        player.Area.Monsters[1001] = ordinary;
        player.Area.Monsters[1002] = scripted;
        player.Area.Monsters[1003] = hidden;
        player.Area.Monsters[1004] = minion;
        player.Area.Monsters[1005] = desecrated;

        Game.StopCorpseBlocking(player, 1001, ordinary);
        Game.StopCorpseBlocking(player, 1002, scripted);
        Game.StopCorpseBlocking(player, 1003, hidden);
        Game.StopCorpseBlocking(player, 1004, minion);
        Game.StopCorpseBlocking(player, 1005, desecrated);

        Assert.False(double.IsNaN(ordinary.CorpseExpiresAt));
        Assert.True(double.IsNaN(scripted.CorpseExpiresAt));
        Assert.True(double.IsNaN(hidden.CorpseExpiresAt));
        Assert.True(double.IsNaN(minion.CorpseExpiresAt));
        Assert.True(double.IsNaN(desecrated.CorpseExpiresAt));

        // Still present before the 60 s lifetime elapses.
        await Game.ExpireOrdinaryCorpses(player);
        Assert.True(player.Area.Monsters.ContainsKey(1001));

        // Once expired, only the ordinary corpse is retired and marked consumed; protected bodies remain.
        ordinary.CorpseExpiresAt = Game.AreaTime(player) - 0.1;
        await Game.ExpireOrdinaryCorpses(player);
        Assert.False(player.Area.Monsters.ContainsKey(1001));
        Assert.True(ordinary.CorpseConsumed);
        Assert.True(player.Area.Monsters.ContainsKey(1002));
        Assert.True(player.Area.Monsters.ContainsKey(1003));
        Assert.True(player.Area.Monsters.ContainsKey(1004));
        Assert.True(player.Area.Monsters.ContainsKey(1005));

        // Alva / Incursion: IncursionPastPlugin states (32669, 6-byte LE) are ported, preserved in multi-entry 0x1d
        // plugin lists, and generate isolated past room sub-areas beside the map so entering Alva's portal teleports
        // the player and spawns room monsters inside the past sub-area rather than on the original map around Alva.
        IncursionModule.LoadData();
        Assert.Equal(IncursionPastGeneration.PluginCode, IncursionTables.PluginId);
        Assert.Equal(IncursionPastGeneration.PluginId, AreaTerrainPlugins.NameOf(IncursionPastGeneration.PluginCode));
        byte[] samplePastState = IncursionPastGeneration.EncodeState(0x7206, 4);
        Assert.Equal(6, samplePastState.Length);
        Assert.True(LevelGenerator.PortsLeaguePlugin(IncursionPastGeneration.PluginId, samplePastState));
        Assert.False(LevelGenerator.PortsLeaguePlugin(IncursionPastGeneration.PluginId, [0, 0, 0, 0, 0, 0]));
        Assert.False(LevelGenerator.PortsLeaguePlugin(IncursionPastGeneration.PluginId, [0x06, 0x72, 13, 0, 0, 0]));
        Assert.Equal((0x7206, 4), IncursionPastGeneration.DecodeState(samplePastState));

        if (File.Exists(Path.Combine(TestEnvironment.Repository, "data", "game-files.zip")))
        {
            const string mapArea = "MapWorldsStrand";
            ushort mapHash = (ushort)ClientTables.Table("WorldAreas").First(r => r.TextOrNull("Id") == mapArea).Int("HASH16");
            var planStats = new Dictionary<uint, int> { [Stat.MapIncursionLeague] = 1 };
            var planned = IncursionEncounter.PlanTerrain(new AreaStatsRequest("AlvaTester", "Standard", mapHash, null)
            {
                Seed = 777123u,
                AreaStats = planStats,
            });
            Assert.NotNull(planned);
            Assert.Equal(IncursionTables.SpotsPerArea, planned!.Count);
            Assert.All(planned, p =>
            {
                Assert.Equal(IncursionPastGeneration.PluginCode, p.Plugin);
                Assert.True(IncursionPastGeneration.IsSupportedState(p.State));
            });

            uint mapSeed = ServerLevels.PlayableSeed(mapArea, 777123u, 68, null, LeagueCategory.None, planned);
            var mapLayout = AreaLayouts.For(mapHash, mapSeed);
            Assert.NotNull(mapLayout.Level);
            var pastRecords = mapLayout.Level!.Records.Where(r => r.FeatureRow == IncursionPastGeneration.FeatureRow).ToList();
            Assert.Equal(planned.Count, pastRecords.Count);
            Assert.All(pastRecords, r => Assert.True(r.FeatureWorldArea >= 0));

            // Every past room's telepad is walkable, inside its own FeatureArea, and disconnected from the main map spawn.
            var mainReach = AreaPopulation.Reachable(mapLayout.GridW, mapLayout.GridH, mapLayout.Walkable!, (mapLayout.SpawnX, mapLayout.SpawnY));
            Assert.NotNull(mainReach);
            var primary = mapLayout.Level.Records[0];
            for (int i = 0; i < pastRecords.Count; i++)
            {
                var rec = pastRecords[i];
                var (roomHash, _) = IncursionPastGeneration.DecodeState(planned[i].State);
                var tableRoom = IncursionTables.RoomByHash16(roomHash);
                Assert.NotNull(tableRoom);
                var geom = IncursionRoom.Read(tableRoom!.PastArm);
                Assert.NotNull(geom);
                var placed = rec.Rooms.FirstOrDefault(r => string.Equals(r.Room.Path, tableRoom.PastArm, StringComparison.OrdinalIgnoreCase));
                Assert.NotNull(placed);
                var centre = (X: placed!.X * IncursionRoom.TileCells + placed.Room.Width * IncursionRoom.TileCells / 2,
                              Y: placed.Y * IncursionRoom.TileCells + placed.Room.Height * IncursionRoom.TileCells / 2);
                var telepad = IncursionRoom.At(centre, geom!.Telepad!.Value);
                Assert.True(mapLayout.WalkableFor(telepad.X, telepad.Y, 0));
                Assert.False(mainReach![telepad.Y * mapLayout.GridW + telepad.X]);
                // Past sub-area sits outside the primary map rectangle.
                Assert.True(rec.X >= primary.X + primary.W || rec.Y >= primary.Y + primary.H);
            }
            // AreaExits must never hijack IncursionPortal2 or link main-map transitions into IncursionPast sub-areas.
            Assert.DoesNotContain(mapLayout.Level.Exits, e => e.Object.Type.Contains("IncursionPortal", StringComparison.OrdinalIgnoreCase));

            // Also verify a .dgr map generates cleanly with IncursionPastPlugin sub-areas.
            const string dgrMap = "MapWorldsCage";
            ushort dgrHash = (ushort)ClientTables.Table("WorldAreas").First(r => r.TextOrNull("Id") == dgrMap).Int("HASH16");
            uint dgrSeed = ServerLevels.PlayableSeed(dgrMap, 777124u, 68, null, LeagueCategory.None, planned);
            var dgrLayout = AreaLayouts.For(dgrHash, dgrSeed);
            Assert.NotNull(dgrLayout.Level);
            Assert.Equal(planned.Count, dgrLayout.Level!.Records.Count(r => r.FeatureRow == IncursionPastGeneration.FeatureRow));

            // End-to-end IncursionEncounter flow: reveal portal + Alva on the original map, talk to open portal,
            // click portal -> player teleports into pastRecords[0] and all spawned Incursion monsters stand inside
            // pastRecords[0] (never on the original map around Alva).
            var instance = new InstanceState();
            await using var wire = await ScarabEncounterTests.Wire.Open(instance, mapLayout, mapSeed, "AlvaTester");
            var alvaPlayer = wire.Player;
            alvaPlayer.Clock.Start();
            alvaPlayer.Connection.PlayerSent = true;
            Program.InGame[alvaPlayer] = 0;
            try
            {
                var encounter = new IncursionEncounter();
                await encounter.Populated(new AreaPopulated(alvaPlayer, 68, AreaPopulation.PopulationSeed(mapHash, mapSeed), []));
                Assert.True(encounter.Has(alvaPlayer));

                static System.Text.Json.JsonElement SavedIncursion(InstanceState inst) =>
                    System.Text.Json.JsonDocument.Parse(inst.ContentState["Incursion.encounter.v1"]).RootElement;

                var firstSpot = SavedIncursion(instance).GetProperty("Run").GetProperty("Spots")[0];
                var alvaSpot = (X: firstSpot.GetProperty("Item1").GetInt32(), Y: firstSpot.GetProperty("Item2").GetInt32());
                // Move player beside Alva on the original map and advance to reveal portal & Alva.
                alvaPlayer.Walk.Place(alvaSpot.X, alvaSpot.Y, Game.AreaTime(alvaPlayer));
                await encounter.Advance(alvaPlayer, 0.1);
                await encounter.Advance(alvaPlayer, 0.1);
                Assert.NotEqual(0u, encounter.AlvaOf(alvaPlayer));
                Assert.True(await encounter.Talk(alvaPlayer));

                var savedOpen = SavedIncursion(instance);
                uint portalId = savedOpen.GetProperty("Portal").GetUInt32();
                var portalCellEl = savedOpen.GetProperty("PortalCell");
                var portalCell = (X: portalCellEl.GetProperty("Item1").GetInt32(), Y: portalCellEl.GetProperty("Item2").GetInt32());
                Assert.NotEqual(0u, portalId);

                // Walk to IncursionPortal1 and click it -> player teleports into the isolated past sub-area.
                alvaPlayer.Walk.Place(portalCell.X, portalCell.Y, Game.AreaTime(alvaPlayer));
                Assert.True(await encounter.OnUse(alvaPlayer, new InstanceTransfer.UseSkillOnObject(portalId, 0x2909, 1, 0), Game.AreaTime(alvaPlayer)));
                Assert.True(encounter.IsActivePause(alvaPlayer));

                var sub0 = pastRecords[0];
                int sx0 = sub0.X * IncursionRoom.TileCells, sy0 = sub0.Y * IncursionRoom.TileCells;
                int sx1 = (sub0.X + sub0.W) * IncursionRoom.TileCells, sy1 = (sub0.Y + sub0.H) * IncursionRoom.TileCells;
                var landed = alvaPlayer.Walk.Position(Game.AreaTime(alvaPlayer));
                Assert.InRange(landed.X, sx0, sx1 - 1);
                Assert.InRange(landed.Y, sy0, sy1 - 1);
                Assert.False(mainReach![landed.Y * mapLayout.GridW + landed.X]);

                var savedInside = SavedIncursion(instance);
                var spawnedIds = savedInside.GetProperty("Run").GetProperty("Monsters").EnumerateArray().Select(e => e.GetUInt32()).ToList();
                Assert.NotEmpty(spawnedIds);
                foreach (uint monsterId in spawnedIds)
                {
                    Assert.True(alvaPlayer.Area.Monsters.TryGetValue(monsterId, out var mon));
                    var mp = mon!.Walk.Position(Game.AreaTime(alvaPlayer));
                    Assert.InRange(mp.X, sx0, sx1 - 1);
                    Assert.InRange(mp.Y, sy0, sy1 - 1);
                }
                foreach (var prop in savedInside.GetProperty("Treasures").EnumerateObject())
                {
                    var cell = prop.Value.GetProperty("Cell");
                    Assert.InRange(cell.GetProperty("Item1").GetInt32(), sx0, sx1 - 1);
                    Assert.InRange(cell.GetProperty("Item2").GetInt32(), sy0, sy1 - 1);
                }

                // When the incursion timer expires, the player returns beside Alva on the original map and room monsters clear.
                await encounter.Advance(alvaPlayer, 1.5);
                await encounter.Advance(alvaPlayer, 30.0);
                Assert.False(encounter.IsActivePause(alvaPlayer));
                var returned = alvaPlayer.Walk.Position(Game.AreaTime(alvaPlayer));
                Assert.True(mainReach![returned.Y * mapLayout.GridW + returned.X]);
                Assert.True(double.Hypot(returned.X - alvaSpot.X, returned.Y - alvaSpot.Y) <= 15);
            }
            finally
            {
                Program.InGame.TryRemove(alvaPlayer, out _);
            }
        }
    }
}
