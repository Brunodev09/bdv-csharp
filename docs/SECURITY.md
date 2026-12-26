# Security

What the engine and the editor open to other programs, web pages and the network, and what keeps it closed.
Gate: `dotnet run tools/check_security.cs`.

## Development ports

`tools/Live` (which the editor runs on) and a web game's `--status-port` listen on `127.0.0.1`. Their HTTP routes run C#
(`/eval`), start projects (`/run`) and write files, because that is how you and your agents drive them. Whoever can use such a
port can do what your account can do, so two rules hold (`src/BdvEngine/Dev/LocalOnly.cs`):

- **Only this computer.** The ports are never open to the network.
- **No web pages.** A browser lets any site you visit send requests to `localhost`. Such a request carries headers the page
  cannot remove (`Origin`, `Referer`, `Sec-Fetch-Site`) and gets 403, as does one that asks for another host name (DNS
  rebinding). `curl`, scripts and an address you type yourself work.

Other programs you run can use the ports; they can already do anything you can. A finished game has no such port.

A game started by **Rewind** also listens on `127.0.0.1` for the app. It drops a connection that does not begin with a command,
which is how a web page's request looks.

## Opening a project runs its code

The editor and Rewind compile a project and run it, with your account's rights, as Unity and Godot do. Open only projects you
trust. Rewind asks once: a project it has not seen waits for you to press Play. There is no link a web page could open.

## Multiplayer

A session over UDP is encrypted by default (`NetConfig.Encrypt`, `src/BdvEngine.Core/Net/Secure/SecureTransport.cs`): a new
key exchange per connection, then AES-256-GCM for every datagram.

- Someone on the network path reads neither the messages nor the password, and cannot replay or change a datagram.
- A host answers a new address only after it proved that it receives there. A forged join costs the host no memory and cannot
  make it send its world to a stranger.
- Damaged or hostile datagrams are dropped and counted, never thrown (`tools/check_net.cs` sends 30 000 of them).

Host and clients must agree: a build from before 2026-12-25, or one with `Encrypt = false`, cannot join an encrypted host.
`BDV_NET_PLAIN=1` on both sides turns it off to read the traffic while you debug. Steam sessions use Steam's own encryption.

**What it does not do by itself:** a client accepts whichever host answers. Someone who can *alter* the traffic could pose as
the host. For a public server, keep its identity and give clients its fingerprint:

```csharp
// server
config.Security = new NetSecurity { Identity = NetSecurity.LoadOrCreateIdentity("server.key") };
// client: the text the server prints as session.Sealed.Fingerprint
config.Security = new NetSecurity { ExpectedServerFingerprint = "9f2c…" };
```

`server.key` and a dedicated server's `server.json` (its password is in it) are readable by your account only. A password given
as `--password` is visible to other users of that computer in the process list; put it in `server.json` instead.

The engine cannot know a game's rules. A game's host must check what a client asks for (may it pick this up, is it near
enough), as `NetReplication`'s host authority is made for.

## Files

- A resource or scene file can name only classes that are resources or scripts, never any class of the program.
- Save slots and web storage turn names into safe file names.
- Models are self-contained `.glb` files; they cannot point at other files.

## Bundled libraries

NuGet packages: `dotnet list package --vulnerable --include-transitive` on each project (none on 2026-12-25). `natives/` has its
origin and checksums in each folder's README. Keep the .NET SDK up to date: a published game carries the runtime it was built
with.

## Reporting a problem

Open an issue that says only that you found a security problem, without the details; the owner will arrange a private way to
send them.
