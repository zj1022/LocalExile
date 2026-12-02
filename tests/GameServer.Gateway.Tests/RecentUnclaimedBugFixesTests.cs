using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;
using GameServer.Modules.Atlas;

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
    }
}
