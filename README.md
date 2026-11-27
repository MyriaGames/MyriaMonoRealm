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

**Next, P2:** the tick loop running the shared simulation (`Myria.Mono.Lib`'s `WorldSim`)
authoritatively for one player, with a SignalR game connection. Until then nobody is ever
"online" here.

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
