# AGENTS.md

Repo level notes for anyone, human or agent, working in this repo.

## What this repo is

`TFM.PublicSuffix`: Public Suffix List parsing for ASP.NET Core. It turns a request host into the
registrable domain a cookie can be scoped to, from an embedded copy of the list, with an optional
background refresh. It targets `net8.0;net9.0;net10.0;net11.0`, and `global.json` pins SDK 11, the
first that builds net11.0. `TFM.WebSessionID` and the TFM tracking packages depend on it.

The layout, the MSBuild property split, the version schema and the workflows follow the TFM NuGet
package scaffold (`TFM.NuGetScaffold`) and are documented in `docs/`. The repo was converted to
that layout when it moved to Forgejo; the package id, namespaces and public API did not change.

## Architecture

| Piece | File | Role |
| --- | --- | --- |
| Lookups | `src/TFM.PublicSuffix/Classes/PublicSuffixList.cs` | Public static entry point: `GetPublicSuffix`, `GetRegistrableDomain`, `GetCookieDomain`, `IsPublicSuffix`, `ListInfo`. Holds the current rules as one immutable snapshot, swapped by a single reference assignment, so reads take no lock. |
| Rules | `src/TFM.PublicSuffix/Classes/PublicSuffixRules.cs` | Internal parser, rule table and matcher. One table holds plain rules, wildcard parents and exceptions as flags. Also records the publication date, whether the ICANN marker was seen, and any section left unclosed. |
| Labels | `src/TFM.PublicSuffix/Classes/Labels.cs` | Internal host normalisation: lower cases, rejects addresses and empty labels, and punycodes the copy used for matching so a unicode host and its `xn--` spelling agree. |
| Refresh | `src/TFM.PublicSuffix/Classes/PublicSuffixRefreshService.cs` | Internal `BackgroundService`. Conditional download with the previous `ETag`, doubling retry, and `Rejection` checks before a downloaded list is trusted. |
| Registration | `src/TFM.PublicSuffix/Extensions/ServiceExtensions.cs` | `AddTFMPublicSuffix()`, idempotent. Binds the options from `TFM:PublicSuffix` on the first call only. Lookups work without it; it only adds the refresh. |
| Options | `src/TFM.PublicSuffix/Models/PublicSuffixOptions.cs` | Refresh switch, source URL, intervals, retry window and the rejection thresholds. `Problem()` says why a set of options is unusable. |
| Baseline | `src/TFM.PublicSuffix/Data/public_suffix_list.dat` | The embedded list. Committed, not downloaded at build time. |
| Benchmarks | `benchmarks/` | BenchmarkDotNet. Not in the solution, so CI never restores it. `docs/benchmarks.md` has the figures and commands. |
| Weekly update | `.forgejo/workflows/update-list.yml` | Refreshes the baseline and pushes it to `master`, which releases it. |

## Decisions that are not obvious from the code

- **No request waits on the network.** The embedded copy serves every lookup from process start;
  the refresh replaces it later, or never.
- **A downloaded list must prove itself.** Captive portal pages, proxy error documents and
  truncated transfers all arrive as a `200` and parse cleanly, so a candidate needs the ICANN
  marker, an end marker for every section it begins, at least `MinimumRuleCount` rules, and at least
  `MinimumRuleCountRatio` of the embedded copy's size. Do not relax these to make a test pass.
- **Both halves of the list load.** The private section is what makes `foo.blogspot.com` its own
  registrable domain; dropping it would let a cookie be scoped too widely.
- **The host is attacker controlled.** The cost of a lookup must not grow with the number of labels
  beyond a plain scan, and there is no per host cache, because its keys would be unbounded. The
  matcher stops at the deepest rule in the list.
- **The rule table is hand written.** Its hash runs right to left, so one pass over the host hashes
  every suffix without a substring. `docs/benchmarks.md` compares it with a `Dictionary`.
- **The refresh never throws out of `ExecuteAsync`.** By default .NET stops the host when a background
  service throws. Unusable options log one `Error` and turn the refresh off.
- **The baseline is refreshed weekly, by a workflow.** It releases only when a rule changed, and only
  after the full test suite passes on the new list. By hand: `dotnet build src/TFM.PublicSuffix
  -p:RefreshPublicSuffixList=true`. Both rewrite the date and commit at the top of `README.md`, and a
  test holds the two together. An ordinary build never touches the network.

## Build and test

```powershell
dotnet build --configuration Release
dotnet test  --configuration Release --no-build
```

The tests run the Public Suffix List's own reference vectors (`tests/TFM.PublicSuffix.Tests/tests.txt`,
embedded so the theory cannot silently find no cases).

Restore needs `FORGEJO_USER` and `FORGEJO_TOKEN` in the environment because `nuget.config` reads
the Forgejo package registry credential from them, although this repo has no `TFM.*` dependencies.
See `docs/publishing.md`.

Warnings become errors only when `ContinuousIntegrationBuild=true`. To reproduce what CI enforces:

```powershell
dotnet build --configuration Release -p:ContinuousIntegrationBuild=true
```

## Hosting

The repo lives on Forgejo (`git.twofatmonkeys.com`), where CI runs and releases are cut. Releases
publish to the private TwoFatMonkeys Forgejo feed and, because `PublishToNuGetOrg` is `true`, to
nuget.org with the organisation's `NUGET_ORG_API_KEY` secret. Forgejo requires sign-in for
everything, so Forgejo push-mirrors every branch and tag to the public
`github.com/twofatmonkeys/TFM.PublicSuffix`. `RepositoryUrl`, the README links and SourceLink all
point at GitHub so nuget.org users can reach the source.

## Rules

- **Push to Forgejo only, never to GitHub.** The GitHub repo is a mirror: each sync overwrites its
  branches and tags with Forgejo's, so a commit pushed straight to GitHub is lost. Its Actions are
  off, so nothing there builds or publishes.
- **Do not move a shared property into a csproj.** The three level props split (repo, `src`,
  `tests`) is the standard. The csproj carries package identity, description, tags, dependencies,
  and the embedded list with its two targets.
- **Do not hardcode a version anywhere.** `VersionMajor` in `Directory.Build.props` is the only
  version value in the repo. CI supplies the rest. See `docs/versioning.md`.
- **Keep `build.yml` and `tag-and-release.yml` free of configuration.** They are byte identical in
  every TFM package repo and read what they need from `Directory.Build.props` at run time.
- **Keep the public API binary compatible within a major.** The package is public on nuget.org.
  Check a change with `dotnet pack -p:EnablePackageValidation=true
  -p:PackageValidationBaselineVersion=<last release> -p:VersionPrefix=<anything higher>`. Without the
  last one the local placeholder version fails the check by itself.
- **Cover the failure paths in tests**: rejected downloads, `304`s, retries and their ceiling,
  cancellation, malformed hosts.
- **Update this file and `docs/` in the same commit** as any change to the layout or the public
  surface.
