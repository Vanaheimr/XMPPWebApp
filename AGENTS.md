# Working on XMPPWebApp

An XMPP client as a web page, for one person and one XMPP account: a C# process
holds the XMPP connection and serves a JSON API, and a TypeScript page talks to
it. [README.md](README.md) explains what it does and why. Read its *Security
notes* before you touch sign-in, the account, media or the archive. Use English
for code, comments, documentation and commit messages.

## Find the right file

| Area | Files |
| --- | --- |
| Command line, HTTP server, start | `src/XMPPWebApp/Program.cs` |
| JSON API and event stream | `src/XMPPWebApp/XMPPWebAPI.cs` |
| Connecting, retrying, XMPP events | `src/XMPPWebApp/XMPPWebAPI.XMPP.cs` |
| Reading the server's archive after connecting | `src/XMPPWebApp/XMPPWebAPI.CatchUp.cs` |
| Conversations in memory and on disk, media | `src/XMPPWebApp/Chats/` |
| Rooms | `src/XMPPWebApp/Rooms/` |
| Account file and private files | `src/XMPPWebApp/Account/`, `src/XMPPWebApp/PrivatePaths.cs` |
| The page | `src/Frontend/src/`: `pages/`, `chat/store.ts`, `api/client.ts` |
| Tests | `src/XMPPWebApp.Tests/` (NUnit), `src/Frontend/tests/` (`node --test`) |

The protocol, OMEMO included, is in `libs/Ratatoskr` and the HTTP server in
`libs/Hermod`. Both are submodules with their own repositories and tests. Fix a
bug where it is, not with a workaround here.

## Rules to keep

- **Every route below `/api/v1` asks for the session first**, before it reads
  the body. A route that changes something also calls `RefuseCrossSite`.
- **The stored XMPP password never reaches the browser**, and it is not reused
  when the JID or the endpoint changes.
- **Nothing that came over the wire becomes HTML.** Use text nodes or the
  `html` template of `html.ts`, which escapes. Never pass such text to `raw()`.
  Links and pictures go through `chat/links.ts`.
- **A JID, a file name or a URL is a stranger's text.** It becomes a path only
  through `ChatArchivePaths`, and it is fetched only through `MediaStore`.
- **What a peer can make grow needs a limit**: tables, queues, memory and disk.
- **The archive is append-only.** A correction or a receipt is another line for
  the same message. Lines that are already on disk have to stay readable.
- **The chat store raises its events while it holds its lock.** Do no disk or
  network access in a handler.
- **`HowToSend` decides whether a message to a contact is encrypted.** A
  conversation that was encrypted before is not continued in the clear unless
  the user turned encryption off. An encrypted line is marked as such.
- Files with secrets or conversations are written with `OwnerOnlyFile` or
  owner-only rights, and never into the repository.

## Build and test

You need the .NET 11 SDK and Node.js 24.11 or newer. After cloning, and after a
pull that moved a submodule:

```sh
git submodule update --init
```

Then:

```sh
dotnet build src/XMPPWebApp/XMPPWebApp.csproj
dotnet test src/XMPPWebApp.Tests/XMPPWebApp.Tests.csproj
npm --prefix src/Frontend run typecheck
npm --prefix src/Frontend test
```

- Build the app before the tests. It runs npm and webpack and embeds
  `src/Frontend/dist`; the test project does not, and fails without that folder.
- Run one test class with `--filter FullyQualifiedName~ChatStoreTests`.
- Do not run `dotnet test` on `XMPPWebApp.slnx` for a change to the app. The
  solution also holds the test suites of all libraries.
- Five tests check Unix file modes and are skipped on Windows. CI runs on
  Windows and Debian 13.
- For work on the page, see [Development](README.md#development).

## Writing tests

- Add a test that fails without the change.
- The end-to-end tests start a real `XMPPServer` from Ratatoskr and sign in with
  a real client. Do not mock the protocol.
- Wait for a condition with the fixture's `Until(...)`, never for a fixed time.
  Its 20 seconds are deliberate. If a wait times out, look for the event that
  was missed before you raise the limit.
- Being connected is not being ready. Before sending encrypted messages, wait
  for `Client.OmemoAnnounced`, not `OmemoEnabled`. Before publishing an avatar,
  wait until the server knows that the app wants avatars, see
  `AvatarEndToEndTests.ToldWhatItWants`.
- Compare control characters with `Is.EqualTo`, not `Does.Contain`. The latter
  compares by culture and ignores some of them.

## Submodules

- The commit pins `Ratatoskr`, `Hermod`, `Styx`, `MetrologicalCBOR.NET` and
  `TOTP.NET`. They reach for each other as siblings, so all five have to be
  there, side by side under `libs/`.
- Moving a pin is a change of its own. Run the tests of the app and of
  Ratatoskr against it, and pin only commits that are on GitHub.
- `.gitmodules` names the public GitHub URLs only. Private mirrors belong in
  `.git/config`.
- A new library also goes into `XMPPWebApp.slnx`, `README.md` and the comments
  of both workflows.

## Style

- Follow the code around you: framework type names (`String`, `Boolean`),
  aligned columns, `#region` blocks, XML documentation and parameters in
  PascalCase. New C# files start with the Apache 2.0 header of the others.
- Comments say why, and what went wrong before.
- Keep the line endings and the byte order mark a file already has. `*.sh` files
  always use LF.

## Prepare the change

- Update [README.md](README.md) when an option, a route, a limit or a security
  property changes.
- `SECURITY-REPORT.md` is ignored by git on purpose. Never commit it or quote
  from it in a commit, an issue or a pull request.
- Never commit an account, a password or a conversation, not even in a test or
  a log.
- State which checks you ran and which you left out.
