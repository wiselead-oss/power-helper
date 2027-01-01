# Versioning & Release Strategy

Power Helper follows **[Semantic Versioning 2.0.0](https://semver.org/)**, driven by **[Conventional Commits](https://www.conventionalcommits.org/)**, automated with **[Release Please](https://github.com/googleapis/release-please)**, and stamped into every build by **[MinVer](https://github.com/adamralph/minver)**.

## Version format

```
vMAJOR.MINOR.PATCH[-PRERELEASE]
```

- **MAJOR** (`1.0.0`+): breaking changes to settings schema, CLI/installer compatibility, or supported OS baselines.
- **MINOR**: new backwards-compatible user-facing features (`feat:`). While the project is on `0.x.y`, breaking changes (`feat!:` / `BREAKING CHANGE:`) also bump MINOR rather than jumping prematurely to `1.0.0`.
- **PATCH**: backwards-compatible bug fixes (`fix:`) and maintenance releases.
- **Pre-releases**:
  - **Local / CI dev builds** (between tags): MinVer automatically stamps `NEXT_PATCH-dev.0.<commit-height>` (for example `0.1.3-dev.0.4`).
  - **Tagged pre-releases** (release candidates / betas): push a SemVer pre-release tag such as `v0.3.0-rc.1`. GitHub Releases automatically marks it as a pre-release.

## Single source of truth

- **Git tags (`vX.Y.Z`)** are the single source of truth for assembly, file, and informational versions across `PowerHelper.Core`, `PowerHelper.Windows`, and `PowerHelper.App` via `Directory.Build.props` (MinVer).
- **`.release-please-manifest.json`** tracks the latest published release version for Release Please.
- **`ApplicationDisplayVersion`** in `src/PowerHelper.App/PowerHelper.App.csproj` holds the plain `MAJOR.MINOR.PATCH` string required by MAUI/Mac Catalyst bundle metadata (`CFBundleShortVersionString`). It is updated automatically by Release Please (`<!-- x-release-please-version -->`) and overridden at publish time by `.github/workflows/release.yml`.
- **`ApplicationVersion`** (integer bundle build number) is computed deterministically in `release.yml` as `MAJOR * 10000 + MINOR * 100 + PATCH` so macOS and Windows bundle versions increase monotonically.

## Commit & PR conventions

Pull request titles are validated by `.github/workflows/conventional-pr.yml` because PRs are squash-merged into `main`:

| Prefix | Effect on version | Changelog section |
|---|---|---|
| `feat:` | Minor bump | Added |
| `fix:` | Patch bump | Fixed |
| `feat!:` or `BREAKING CHANGE:` footer | Major bump (Minor while `0.x`) | Added / Changed |
| `perf:`, `refactor:`, `revert:` | Patch (when released) | Changed |
| `docs:` | No bump alone | Documentation |
| `chore:`, `ci:`, `build:`, `test:`, `style:` | No bump | Hidden |

To force a specific release version (for example promoting `0.x` to `1.0.0` or cutting `0.2.0`), include a `Release-As: X.Y.Z` footer in a commit on `main`.

## How releases happen

### Standard automated release (recommended)

1. Merge Conventional Commit PRs into `main`.
2. `.github/workflows/release-please.yml` opens or updates a **Release PR** (`chore(main): release X.Y.Z`) that updates `CHANGELOG.md`, `.release-please-manifest.json`, and `ApplicationDisplayVersion`.
3. Review and merge the Release PR.
4. Release Please creates the `vX.Y.Z` tag and GitHub Release, then immediately invokes `.github/workflows/release.yml` to build and attach:
   - `PowerHelper-Setup-X.Y.Z.exe` (Windows Inno Setup installer)
   - `PowerHelper-X.Y.Z-win-x64.zip` (Windows self-contained portable archive)
   - `PowerHelper-X.Y.Z-macos.zip` (universal macOS `.app` bundle)

### Manual / pre-release tag

For release candidates or ad-hoc tags:

```bash
git tag -a v0.3.0-rc.1 -m "Release v0.3.0-rc.1"
git push origin v0.3.0-rc.1
```

Pushing any valid `v*.*.*` SemVer tag triggers `.github/workflows/release.yml` directly. Tags containing a `-` suffix are automatically flagged as GitHub pre-releases.

## Local overrides

To publish locally with an explicit version without creating a git tag:

```bash
dotnet publish src/PowerHelper.App/PowerHelper.App.csproj -c Release -f net10.0-windows10.0.19041.0 -r win-x64 \
  --self-contained true -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true \
  -p:MinVerVersionOverride=0.2.0 -p:ApplicationDisplayVersion=0.2.0 -o publish
```

## Runtime version display & update checks

`PowerHelper.Versioning.AppVersion` reads `AssemblyInformationalVersionAttribute` (falling back to `AssemblyName.Version`) and parses it as a `SemanticVersion`:

- The Settings window footer displays `v<DisplayString>` (e.g. `v0.2.0` for releases, `v0.1.3-dev.0.4` for dev builds).
- `UpdateCheckService` compares the latest GitHub Release tag against the running `SemanticVersion` using SemVer 2.0.0 precedence rules, so pre-release/dev builds (`0.2.0-dev.0.4`) are notified when stable `0.2.0` ships.
