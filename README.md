# Myria — Mono Realm Server

The realm server for **Myria.Mono**, the MonoGame client. It runs the world in real time and is
the authority over it: monster positions and AI, combat, player positions, characters. The client
sends input and shows the result. That's what lets players fight the same monster together.
The design is option A in
[`Myria.Mono/docs/SERVER_MODEL.md`](https://github.com/MyriaGames/MyriaWorld/blob/main/docs/SERVER_MODEL.md).

Mono realms are separate from the classic realms (`Myria.Server.ClassicRealm`) that the WPF and
Console clients use: their own database, their own characters, and a different ruleset (real-time
combat). Only the **Auth server** is shared. It issues the login token both kinds of realm accept,
and it lists Mono realms only to the Mono client (`GET /api/realms?client=mono`).

## Status

**P1 (realm skeleton): done.**
- Auth: the Auth server's JWTs, validated with the shared key. Tokens issued before a password
  change are refused (session revocation).
- Characters: list, create (name, race and class only; the realm builds the character with the
  same rules the client uses offline), load, delete. Up to 5 per account; names are unique across
  the realm.
- The operator API, with the same routes and gates as the classic realm: Auth's account delete,
  rename and session revocation, plus the admin site's bans, lookups and search.
- Same hardening as the classic realm: refuses to start in Production with placeholder secrets or
  without HTTPS, rate limits, security log lines in the shared format.

**P2 (the world): done in code, not yet play-tested.**
- `World/WorldHost` runs one `Myria.Mono.Lib` `WorldSim` at 20 ticks a second and never pauses.
  Each player gets a snapshot of its part of the map 10 times a second, events as they happen,
  and its character again after kills and deaths.
- `World/WorldHub` (`/hubs/world`, the login token as `?access_token=`): enter the world with one
  character per account, move, target, auto-attack, skills, fast travel, respawn, leave.
- The realm decides and stores everything that matters: position, discovered waypoints (fast
  travel and respawn use them), XP, loot and quests. Saved every minute and when a player leaves.
- The status count, the admin site's online list and kicks are live; bans, password changes,
  account renames and deletes throw the player out of the world first (which saves it).
- NPC services, gathering and equipping went online with P4 (see below).

**P3 (fighting together): done in code, not yet play-tested.**
- Players see each other: every snapshot carries the other players within 80 units (name, class,
  level, position, health), next to the monsters on the player's own face.
- Monsters keep Lib's aggro per player (attacks, skills and poison ticks earn threat, taunting
  skills more) and go for whoever has the most, so a Knight can hold them off the damage dealers.
- A kill pays everyone who fought the monster and stands on its face: full XP and quest credit.
  Players who fell in the fight get the quest credit only, as in Lib. (Loot: see slice 3.)

**P4, slice 1 (non-combat actions): done in code, not yet play-tested.**
- Shop (buy, sell), crafting and upgrading, quests (accept, turn in), equipping, gathering, the
  healer, class and job changes, as hub methods (`Gather`, `Buy`, ... in `WorldHubNames`). They
  run the same rules as offline Mono (`Myria.Mono.Lib` `CharacterActions`) on the character the
  realm holds; the answer carries the changed character, and a save follows within 5 seconds.
- "Is the NPC here" is checked against the map: the player must stand on, or within 15 units of,
  a face of a room the NPC lives in (`NpcReach`). The client's tighter 2.5-unit range still
  decides what it offers.

**P4, slice 2 (chat and parties): done in code, not yet play-tested.**
- Chat (`SendChat`): say (everyone within sight), party, global and whispers; 500 characters at
  most, 5 messages per 5 seconds. The realm's notices go out as codes the client words itself.
- Parties (`World/Parties`, in memory): up to 5, invite (expires after a minute), accept, decline,
  leave, kick, hand over the lead; leaving the world leaves the party. Every snapshot carries the
  party (each member's level, health, nearby or not) for the party frames.
- In a fight, party members standing in the monster's area share the kill even without hitting
  it, and group heals and buffs reach members nearby. Loot stays one roll per player.

**P4, slice 3 (ground loot, the map): done in code, not yet play-tested.**
- A kill's loot is rolled once and lies on the ground where the monster died (2026-11-29). It
  belongs to the party (its members' damage added up) or player without a party that dealt the
  most damage; a tie goes to the killer. Only they see it and can pick it up (`PickUpLoot`,
  within 3 units; snapshots carry the drops a player may take). Drops vanish after 5 minutes, or
  when nobody who may take them is left in the world; at most 30 per player.
- The faces a character has walked on are stored (`VisitedFaces`) and come back with
  `EnterWorld`, so the world map stays explored between sessions.

**Trading (MP5): done in code, not yet play-tested.**
- `ProposeTrade` (within 15 units), `AcceptTrade`/`DeclineTrade`, `OfferTradeItem`,
  `RemoveTradeLine`, `SetTradeGold`, `ReadyTrade`, `CancelTrade`; the realm pushes the window's
  state (`Trade`) to both sides after every change. Any change clears both ready marks.
- The swap runs under the world's lock with Mono.Lib's `TradeRules` (equipment moves as the piece
  itself, upgrades kept; coins 1:1; everything re-checked), and both characters are saved at once.

**Loot master: done in code, not yet play-tested.** The party leader can name a loot master
(`SetLootMaster`, null to clear). Without one every member from the kill can pick up the
party's drops; with one only the loot master can. XP and quest credit stay with each player.
Cleared when the loot master leaves the party. A member who leaves the party loses the claim to
its drops; one who joins later has none.

**Player shops (MP6): done in code, not yet play-tested.**
- `OpenShop` puts a stall at the player's spot, in a city room only (one per character);
  `DepositShopItem`, `WithdrawShopItem`, `SetShopPrice` (0: off sale), `CloseShop` (the whole
  stock back into the bags, or nothing if it doesn't fit). The owner gets its shop as `MyShop`.
- Buyers see stalls in their snapshots (`Shops`), `BrowseShop` within 6 units (`ShopView`, kept
  up to date) and `BuyFromShop`. A shop is open while its owner is online and in its room, or
  has a Merchant's Seal in its stock; then a sale pays a 2% fee.
- Mono.Lib's `ShopRules` (the classic realm's rules; equipment moves as the piece, so upgrades
  are kept). The shop is stored in the owner's character row (`Shop` column, JSON), so stocking
  is one write; a sale saves buyer and seller at once.

**Guilds (MP7), slice 1: done in code, not yet play-tested.**
- `CreateGuild` (tag 1-5 letters or digits, name 3-30; both unique), `InviteToGuild` (officers;
  the invite waits 7 days, also for an offline character), `AcceptGuildInvite`/`DeclineGuildInvite`,
  `LeaveGuild`, `KickFromGuild`, `PromoteInGuild`, `DemoteInGuild`, `TransferGuildLeader`,
  `DisbandGuild`: the classic realm's rules (`Services/GuildStore`), at most 50 members.
- Stored in the realm's database (`Guilds`, `GuildMembers`, `GuildInvites`; migration `Guilds`);
  each world session keeps its membership for the guild chat channel and the tag other players
  see in snapshots. Members online get `Guild` (`GuildInfo`: roster and invites) after every
  change and when a member comes or goes. Deleting a guild leader's character hands the guild to
  the highest-ranked member, or ends it.
- Slice 2: rookies (`InviteRookieToGuild`: elites and up, the invitee below level 20, at most
  50; they get 7% extra kill and job XP, and 3% of their NPC purchases goes to the guild's
  `Treasury`; officers promote them to member), applications (`ApplyToGuild` by tag or name with
  an optional message, `ApproveGuildApplication`/`RejectGuildApplication` by officers,
  `SetGuildApplications` by wards and up; migration `GuildApplications`).
- Slice 3: guild houses and bases. `BuyGuildHouse` (the leader, in a city, 200 silver from the
  treasury) or `FoundGuildBase` (the leader, in the wilds, free) take one of the 32 interior plots
  in world.json (Mono.Lib `GuildPlots`) and put the guild's door where the leader stands;
  `EnterGuildHall`/`LeaveGuildHall` go through it. `BuildGuildRoom` (wards and up; a house's rooms
  cost silver from the treasury, a base's the builder's materials), `SetGuildRoomRank`,
  `DonateToGuild` (any member). The world keeps every hall in memory for the face gate (unbuilt
  and rank-locked rooms, other guilds' plots), the doors in snapshots and taking out whoever may
  no longer be inside; a character leaving the world inside is stored at its door. Migration
  `GuildHalls`.

**Friends and blocks (MP8): done in code, not yet play-tested.** `RequestFriend` (by name, also
offline characters), `AcceptFriend`, `RemoveFriend` (unfriend, decline or withdraw),
`BlockCharacter`, `UnblockCharacter` (`Services/FriendStore`, the classic rules; migration
`FriendsAndBlocks`). The realm pushes `Friends` (friends with online state and place, requests,
blocks) after every change and when a friend comes or goes. A block refuses whispers and silently
drops party invites and trade proposals to the blocker; blocking ends a friendship.

**Next:** play-testing.

## Layout

```
Myria.Server.MonoRealm/           this repo
├─ Myria.Server.MonoRealm/        the server (ASP.NET Core, EF Core on SQLite)
└─ tests/Myria.Server.MonoRealm.Tests/
```

Characters are stored whole, as one JSON document in Myria.Lib's save format: this realm is the
only one that ever writes them, so there's nothing to validate field by field.

## Requirements

.NET 10 SDK, and these sibling checkouts next to this one:

```bash
git clone -b v0.3 https://github.com/MyriaGames/MyriaLib.git Myria.Lib
git clone https://github.com/MyriaGames/MyriaMonoLib.git Myria.Mono.Lib
```

> Until the local `Myria.World` checkout folder is renamed to `Myria.Mono.Lib`, the project
> references `../../Myria.World/Myria.Mono.Lib/Myria.Mono.Lib.csproj`.

## Running locally

```bash
cd Myria.Server.MonoRealm
ASPNETCORE_ENVIRONMENT=Development dotnet run    # http://localhost:5101
```

To list it for the Mono client, add an entry with `"Client": "mono"` to the dev Auth server's
`Realms` (in `appsettings.Development.json`). Auth also calls the operator API on every listed
realm, so only list it while it runs:

```json
{ "Id": "mono-dev", "Name": "Mono Dev", "Url": "http://localhost:5101", "Client": "mono" }
```

## Configuration

| Key | What |
|---|---|
| `Jwt:Key`, `Jwt:Issuer`, `Jwt:Audience` | Must match the Auth server. In Production set `Jwt__Key`. |
| `Admin:InternalSecret` | Must match the Auth server (`X-Internal-Secret`). In Production set `Admin__InternalSecret`. |
| `ConnectionStrings:DefaultConnection` | SQLite file, relative to the output folder (default `Storage/monorealm.db`). |
| `Kestrel:Endpoints:Https` | Required in Production, with a certificate. |
| `ForwardedHeaders:TrustedProxies` | Extra reverse-proxy IPs (loopback is trusted by default). |

## Tests

```bash
dotnet test tests/Myria.Server.MonoRealm.Tests
```

They run the real pipeline in memory (`WebApplicationFactory`) against a temporary SQLite file,
with tokens minted the way the Auth server mints them.

## License

MIT.
