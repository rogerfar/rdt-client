# rdt-client

A web interface and API to manage torrents and NZBs on debrid providers (Real-Debrid, AllDebrid, Premiumize, TorBox, DebridLink, HIGHWAY). It downloads the finished files to the host, unpacks them, and emulates the qBittorrent and SABnzbd APIs so that Sonarr and Radarr can use it as a download client.

## Layout

- `server/RdtClient.Data`: EF Core (SQLite) context, entities, enums and migrations.
- `server/RdtClient.Service`: the business logic, in `Services/`, `BackgroundServices/` and `Helpers/`.
- `server/RdtClient.Web`: the ASP.NET Core host with the controllers and the SignalR hub. It serves the built client from `wwwroot`.
- `server/RdtClient.Service.Test` and `server/RdtClient.Web.Test`: the tests.
- `client/`: the Angular app.
- `Dockerfile` and `root/`: the Docker image and its s6-overlay service scripts.

## How it works

1. A torrent or NZB is added from the web UI, from Sonarr or Radarr through the emulated qBittorrent or SABnzbd API, or from the watch folder. `Services/Torrents.cs` stores it as a queued `Torrent`.
2. `BackgroundServices/TaskRunner` calls `TorrentRunner.Tick()` every second. `Tick` moves each torrent forward one step at a time:
   - it sends queued torrents to the debrid provider
   - it selects the files to download on the provider
   - once the provider has finished, it creates a `Download` for each file and downloads them to the host
   - it unpacks archives with `UnpackClient`
   - it marks the torrent complete and later applies its finished action
3. `BackgroundServices/ProviderUpdater` polls the provider and updates the torrents. Fields that hold provider data are prefixed `Rd` (`RdStatus`, `RdName`, `RdProgress`) for every provider, not only Real-Debrid.
4. `BackgroundServices/WebsocketsUpdater` pushes the torrent list to the browser over SignalR (`/hub`). The client uses the REST API under `/Api` for everything else.

Where things plug in:

- A provider is an `IDebridClient` in `Services/DebridClients/`. It is registered in `DiConfig.cs` and selected in `Torrents.cs` by the `Provider` enum.
- A downloader is an `IDownloader` in `Services/Downloaders/`. `Services/DownloadClient.cs` creates it based on the `DownloadClient` enum.
- Settings are stored in the database and defined in `RdtClient.Data/Models/Internal/DbSettings.cs`. The settings page is generated from that class and its `DisplayName` and `Description` attributes.
- A database change needs an EF Core migration in `RdtClient.Data/Migrations`. Migrations are applied at startup.

## Commands

```sh
dotnet build server
dotnet test server
dotnet watch run --project server/RdtClient.Web   # backend on http://localhost:6500
cd client && npm install && npm start             # UI on http://localhost:4200, proxies /Api and /hub to the backend
cd client && npm run build
```

The backend keeps its database and log in `/data/db` (see `server/RdtClient.Web/appsettings.json`). On Windows that is `\data\db` on the current drive.

## Code standards

Match the style of the surrounding code and keep a change focused on one thing.

C#, mostly enforced by the ReSharper settings in `server/RdtClient.sln.DotSettings`:

- Use CLR type names instead of keywords: `String`, `Int32`, `Int64`, `Boolean`, `Object`. This includes member access (`String.IsNullOrWhiteSpace`).
- Use `var` for locals, braces on every block, and file-scoped namespaces.
- Use primary constructors for injected dependencies, target-typed `new()` and collection expressions (`[]`).
- Nullable reference types are enabled.
- Register new services in `RdtClient.Service/DiConfig.cs`.

Client:

- Components are standalone and use `inject()` for their dependencies. Styling uses Bulma.
- Formatting is Prettier's, configured by `client/.editorconfig`: 2 spaces, single quotes in TypeScript, 120 columns. Format the files you change with `npx prettier --write <file>`.

## Tests

- Add or update tests with every bug fix and behaviour change. The backend tests use xUnit and Moq. The client has no unit tests.
- Put a test class in the folder that mirrors the code under test (`Services/`, `Helpers/`, `Controllers/`) and name tests `Method_Scenario_ExpectedResult`.
- Use `TestSettings` for `ISettings`, and `MockFileSystem` where the code takes an `IFileSystem`. A test that needs real files works in its own temp directory and deletes it afterwards. Fixture files go in `server/RdtClient.Service.Test/TestData/`, which is copied to the test output directory.
- Tests must pass on Linux, because CI and the Docker build run them there. Build paths with `Path.Combine`.
- Progress and completion values (percentages, byte counts, speeds) are a recurring source of bugs. Cover any change to them with tests.

## Pull requests and releases

- CI builds the backend and runs the tests on every push and on pull requests to `main`.
- `CHANGELOG.md` follows Keep a Changelog. Add an entry for every user-visible change to the `## [Unreleased]` section at the top, under `### Added`, `### Fixed` or `### Changed`. Create the section if it is missing. The maintainer moves these entries under the version heading when making a release.
- The maintainer makes a release by pushing a `v*` tag, which publishes the GitHub release and the Docker images. Do not create tags or change version numbers. `<Version>` in `RdtClient.Web.csproj` is a placeholder that the release build replaces.
