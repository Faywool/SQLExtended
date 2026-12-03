# SQLExtended — Releasing

The `.vsix` is built locally and published as a GitHub Release. The in-IDE update check polls a
`version.json` published as a release asset.

```
┌──────────────────────────────┐        ┌──────────────────────────────────────┐
│ your machine                 │        │ GitHub Release  v<version>           │
│ - dotnet build (needs SSMS)  │  gh    │   SQLExtended-<version>.vsix         │
│ - stamp version              ├───────▶│   version.json                       │
│ - write version.json         │        │                                      │
└──────────────────────────────┘        └──────────────────┬───────────────────┘
                                                           │ anonymous HTTPS GET
                                                           ▼
                                        ┌──────────────────────────────────────┐
                                        │ SSMS extension (on each PC)          │
                                        │ - polls version.json on startup      │
                                        │ - shows InfoBar if newer             │
                                        │ - user clicks Download → .vsix       │
                                        └──────────────────────────────────────┘
```

One command does all of it:

```powershell
.\SoluitionDocs\Tools\publish-release.ps1
```

The rest of this document is why it is shaped that way, and what to check when it goes wrong.

---

## 1. Why the build is local

`SQLExtended.csproj` references three SSMS 22 internal assemblies by path out of the install folder
(`$(SsmsInstallDir)`, hardcoded near the top of the project file): `SqlWorkbench.Interfaces.dll`,
`Extensions\Application\SQLEditors.dll` and `Microsoft.SqlServer.GridControl.dll`. More are loaded by
reflection at runtime (`SqlMgmt.dll`, `SQLManagerUI.dll`, the brokered-contracts assembly), but those need
no build-time reference. The three that do are not on NuGet, and a GitHub-hosted runner has no SSMS, so
**CI cannot build the extension.** `.github/workflows/ci.yml` builds and runs the test project only, which is possible
because it links the platform-free sources directly.

If you ever want the container built in CI, the options are, in the order I'd trust them:

1. **Self-hosted runner** with SSMS 22 installed.
2. **Commit the three reference assemblies** and override `SsmsInstallDir` to point at them. Fast and
   reproducible, but it redistributes Microsoft binaries — not acceptable in a public repo.
3. **Install SSMS 22 in the workflow.** Multi-gigabyte download, several minutes per run, and it breaks
   whenever the download URL moves.

Until one of those is worth doing, the local build is not a workaround — it is the release process.

---

## 2. The version, and where it comes from

The version is the **build clock**: `yyyyMMdd.HHmmss.fff` from the operating system's local time, computed
by `SQLExtended.csproj` when `-p:Version=` is not passed. There is no file to keep in step with the tree, so
two builds a month apart cannot disagree about which one is newer — and two builds in the same minute are
distinguishable, which an hour-granularity stamp could not do.

| Consumer | Reads | Why it matters |
|---|---|---|
| `UpdateCheckService.GetCurrentVersion()` | the assembly's `FileVersion` | decides whether the feed is offering something newer |
| Manage Extensions, VSIXInstaller | the `.vsix` manifest's `Identity/@Version` | what the user sees, and what an upgrade compares |
| the update feed | `version.json`'s `version` | what is compared against the assembly |

**They did not agree once.** Nothing stamped the assembly, so it reported `1.0.0.0` while the manifest
said `1.0.19`. Any published version would have read as newer than every installed build: the InfoBar
would appear, the user would install, and it would appear again on the next check, forever, with no way to
make it stop except turning the update check off.

So all three consume the one `$(Version)` the build computed. `FileVersion` is set explicitly to that
literal string — left to the SDK it is derived from `AssemblyVersion` and would read `2026.1203.1655.19123`,
a different value from the manifest for the same build. `InformationalVersion` is `v$(Version)`, which is the
only place the `v` prefix can live (`VSIXInstaller`, `System.Version` and NuGet all reject it in an identity),
and `IncludeSourceRevisionInInformationalVersion` is off so Product version reads exactly
`v20261203.165519.123`. `AssemblyVersion` — the one consumer that cannot hold the string — is the same instant
re-cut as `yyyy.MMdd.HHmm.ssfff` (`2026.1203.1655.19123`) because assembly metadata stores four 16-bit fields;
it is only `UpdateCheckService`'s fallback when `FileVersion` will not parse. The
`StampVsixVersion` target writes `$(Version)` into the **merged** manifest the SDK generates — not into the
committed `source.extension.vsixmanifest`, so a release build leaves the working tree clean and the
committed manifest never needs hand-bumping. `XmlPoke` reports nothing when its XPath matches nothing, so
the target reads the value back and fails the build if the stamp did not take.

`publish-release.ps1` still passes `-p:Version=` (defaulting to the same clock format), so one release's
artifacts and feed share one value even if the build straddles an hour boundary, and verifies the built
`.vsix` and the built assembly both report the version it intended. That check is the point of the whole
arrangement.

### Version format

`yyyyMMdd.HHmmss.fff`, e.g. `20261203.165519.123` — year, month, day, hour, minute, second, millisecond, all
zero-padded. Monotonic within a day and across days, and each component is read as `Int32` by
`System.Version`, so no component is near a ceiling (the 65535 limit belongs to assembly metadata, which is
why `AssemblyVersion` is the one value in a different shape).

**The string is the identity, so it is never re-spelled.** The manifest, the `FileVersion` attribute and
`version.json` all carry the same literal, which is what a person reads in Manage Extensions and in the
InfoBar; every *comparison* goes through `System.Version`, which reads `20261203` as 20261203. What matters is
that nobody hand-writes a differently-spelled version for the same build — `ValidateVersionShape` and the
publish script's shape check enforce `^\d{8}\.\d{6}\.\d{3}$`, and the script's artifact verification
compares the built strings against the intended one.

**Two builds are only the same version if they land in the same millisecond**, which a build does not. That
was the point of moving off hour granularity: `dotnet build` twice in a row produces two versions, so the
second is a valid upgrade. If a rebuild still will not install, the installed copy is the same stamp — pass
`-p:Version=` with a later time rather than waiting for the clock.

---

## 3. Why the feed is `releases/latest/download`, not the GitHub API

The default in `SQLExtendedSettings.UpdateFeedUrl` is:

```
https://github.com/JamTheRadar/SQLExtended/releases/latest/download/version.json
```

That path redirects to the newest **published, non-prerelease** release's asset of that name. Which means:

- **No API call**, so no rate limit. `api.github.com/repos/.../releases/latest` allows 60 requests an hour
  per IP unauthenticated — shared by everyone behind one corporate NAT.
- The download CDN is less likely to be blocked by a corporate proxy than `api.github.com`.
- **The manifest stays ours.** `minRequiredVersion` has no equivalent field in a GitHub release, and it is
  the only way to publish a fix nobody can skip.

Drafts and prereleases are invisible to that URL, which is what makes `-Draft` a safe dry run.

`version.json` is uploaded under a fixed name so the URL always resolves. The `.vsix` asset is versioned,
and `version.json`'s `url` names that specific release's asset rather than the `latest/download` alias, so
an installed build is always offered the exact container the feed described.

**version.json must not have a BOM.** `Json.NET` reads a leading U+FEFF as an unexpected character and
throws; the only report of that is a `Debug.WriteLine` which is not compiled into a Release build, so the
update check would just silently never find anything again. The script writes UTF-8 without a BOM
(`Set-Content -Encoding utf8` on Windows PowerShell 5.1 writes one), and `FetchManifestAsync` strips a
leading BOM defensively in case a future publisher gets it wrong.

---

## 4. Publishing

```powershell
# Build and publish with a date-derived version
.\SoluitionDocs\Tools\publish-release.ps1

# Everything except touching GitHub — build, verify, stage artifacts\ for inspection
.\SoluitionDocs\Tools\publish-release.ps1 -NoPublish

# A draft nobody is offered, to check the release page itself
.\SoluitionDocs\Tools\publish-release.ps1 -Draft

# Explicit version and notes
.\SoluitionDocs\Tools\publish-release.ps1 -Version 20261203.165519.123 -NotesFile .\notes.md

# Skip both gallery uploads and publish the GitHub release only
.\SoluitionDocs\Tools\publish-release.ps1 -NoGallery

# A fix nobody may skip
.\SoluitionDocs\Tools\publish-release.ps1 -MinRequiredVersion 20261203.165519.123
```

Needs the GitHub CLI (`gh auth login`) and, for the build, SSMS 22 installed. Nothing in the tree records the
version, so there is no bump to commit afterwards — the tag `v<version>` and the release are the record.

The same `.vsix` is also pushed to **both** VSIX galleries as second channels, which needs
`$env:VSIXGALLERY_TOKEN` and `$env:SSMSGALLERY_TOKEN` set — see §7. Each is skipped, not failed, when its
own token is missing, and neither token is the other's.

Release notes default to `Build <version>`. **Nothing is extracted from `release-notes.md`
automatically** — each entry in that file is one long unstructured block, so "the first paragraph" of it is
the entire changelog, which is what the InfoBar's Release notes view would then show. Pass `-Notes` or
`-NotesFile` when the notes matter.

### Verifying a release

```powershell
# The feed the extensions poll — should return the version you just published
Invoke-RestMethod 'https://github.com/JamTheRadar/SQLExtended/releases/latest/download/version.json'

# The container that manifest points at — should be 200, don't download it
(Invoke-WebRequest -Method Head (Invoke-RestMethod 'https://github.com/JamTheRadar/SQLExtended/releases/latest/download/version.json').url).StatusCode
```

---

## 5. What users do

### First install

Send them the release page, or the asset URL directly. Close SSMS, then double-click the `.vsix` (or
`VSIXInstaller.exe SQLExtended-<version>.vsix`). It installs per-user, so no admin rights are needed, and
it offers SSMS 22 as the target because the manifest declares `Microsoft.VisualStudio.Ssms`. Uninstall is
the same route in reverse, from **SSMS → Extensions → Manage Extensions**.

If the **SQLExtended** menu doesn't appear, clear the MEF cache (`clearSSMScache.ps1` in the repo root) and
relaunch. The `.vsix` has no post-install step to do that, which the old Inno installer did.

For dropping files onto a test machine instead, see `ManualInstall.md`.

### Updates

On startup the extension polls `version.json`, at most once per 20h per machine, bypassable from
**SQLExtended → Check for Updates…**. If the feed offers something newer, an InfoBar appears at the top of
the IDE with **Download and install · Release notes · Skip this version**, and it says to close SSMS first
— **nothing closes SSMS for them.** That is the real limit of this mechanism: an extension cannot replace
its own loaded assembly, so there is no silent auto-update available at any price.

`minRequiredVersion` removes the Skip button for anyone below it.

### A note on true in-IDE updating

If the browser round trip is the objectionable part, the next step up is a **private gallery**: SSMS reads
Atom/SimpleFeed XML from `Tools → Options → Environment → Extensions → Additional Extension Galleries`, and
an extension in a registered gallery appears under **Manage Extensions → Updates** with an Update button.
Install still happens on restart via VSIXInstaller, but the user never leaves SSMS. GitHub Pages can host
that feed statically. Not implemented as *our* feed — but the VSIX Gallery upload in §7 gives users exactly
this, at the cost of a gallery feed that lists every extension on the gallery rather than only ours. It is
independent of everything above.

---

## 6. Troubleshooting

**`StampVsixVersion failed: the .vsix manifest reports '…' but the build is version '…'.**
The `Identity/@Version` XPath no longer matches the merged manifest — most likely the manifest's XML
namespace changed with a VSSDK update. Fix the XPath in the target; do not remove the check.

**The publish script refuses: "The assembly says X, not Y".**
The build didn't pick up `-p:Version=`. Check that nothing else in the project sets `Version`,
`AssemblyVersion` or `FileVersion`, and that no `AssemblyInfo.cs` has reappeared with those attributes.

**Users see the InfoBar but Download 404s.**
`version.json` uploaded but the `.vsix` didn't, or the asset was deleted from the release. `gh` uploads
both in one call, so this means someone edited the release afterwards.

**The InfoBar never appears even though a newer release exists.**
- The release is a draft or prerelease — `releases/latest/download` does not resolve to either.
- `UpdateCheckEnabled: false` or an empty `UpdateFeedUrl` in
  `%APPDATA%\SQLExtended\SSMS\sqlextended-settings.json`.
- They clicked **Skip this version** — clear it via SQLExtended Settings → Updates → **Clear Skipped
  Version**.
- The 20h cooldown hasn't elapsed — **SQLExtended → Check for Updates…** bypasses it.
- The machine is offline or behind a proxy that blocks `github.com`; the check times out after 10s.
- `version.json` has a BOM (see above). Turn on **SQLExtended Settings → Diagnostics** and check for an
  `UpdateCheckService` entry — the failure is logged there and nowhere else.

**Users get an "unsigned extension" prompt.**
Expected — the container isn't code-signed. For internal distribution that's fine. To remove it, buy a
code-signing certificate and sign the `.vsix` as a post-build step.

**VSIXInstaller: "not installable on any currently installed products".**
The manifest targets `Microsoft.VisualStudio.Ssms` `[22.0,)` — that machine has no SSMS 22.

---

## 7. The VSIX galleries

A VSIX gallery is a free, unmoderated host for extensions: no account, no publisher registration, no
review queue. Step 6 of `publish-release.ps1` uploads to **two of them** after the GitHub release
succeeds:

| Gallery | `-Gallery` | Token | What it is |
|---------|-----------|-------|------------|
| [www.vsixgallery.com](https://www.vsixgallery.com/) | `VsixGallery` (default) | `$env:VSIXGALLERY_TOKEN` | Open VSIX Gallery, the general VS/SSMS one |
| [ssmsgallery.azurewebsites.net](https://ssmsgallery.azurewebsites.net/) | `SsmsGallery` | `$env:SSMSGALLERY_TOKEN` | Open SSMS VSIX Gallery, SSMS extensions only |

**They are the same server (`madskristensen/VsixGallery`) over two different databases.** Same API, same
manifest handling, same badge and feed routes — and entirely separate listings, version histories and
manage tokens. Publishing to one lists nothing on the other; before the second was wired in, our id
returned `200` on www.vsixgallery.com and `404` on ssmsgallery.azurewebsites.net. The SSMS one is also
what the **SSMS Extension Manager** (linked from its front page) installs and updates from, which is the
reason to be on it at all.

It is a **second channel, not the feed.** The extension's own update check still reads
`releases/latest/download/version.json` from GitHub and knows nothing about either gallery. Two things a
gallery adds that a GitHub release cannot:

- A rendered details page — README, tags, description, version history, download count — at
  `/extension/SQLExtended.f1e2d3c4-a5b6-7890-abcd-ef1234567890/` on each host, plus a version badge
  for the README.
- A **per-extension** Atom feed at
  `/feed/extension/SQLExtended.f1e2d3c4-a5b6-7890-abcd-ef1234567890`, which users paste into
  **Tools → Options → Environment → Extensions → Additional Extension Galleries**. That is the mechanism
  §5's *note on true in-IDE updating* describes, and this is the closest thing to it that exists without
  hosting a feed ourselves. Use the per-extension URL, not the gallery-wide `/feed/` — the latter
  carries *every* extension on that gallery, and registering it turns someone's Manage Extensions list
  into the whole gallery.

### The whole API

One `POST` to `/api/upload`, **as `multipart/form-data` with the `.vsix` in a file field** —
`publish-to-gallery.ps1` is that request and nothing else. `-Gallery` picks the host; everything else is
identical between them:

```powershell
.\SoluitionDocs\Tools\publish-to-gallery.ps1 -Vsix .\artifacts\SQLExtended-20261203.165519.123.vsix
.\SoluitionDocs\Tools\publish-to-gallery.ps1 -Vsix .\artifacts\SQLExtended-20261203.165519.123.vsix -Gallery SsmsGallery
```

**The SSMS gallery's dev guide prints the wrong host.** Every endpoint on
<https://ssmsgallery.azurewebsites.net/devguide> — upload URL, badge URL, the GitHub Action it recommends
— says `www.vsixgallery.com`, because the page is the parent site's guide with the branding swapped and
the URLs left behind. Follow it literally and you re-publish to the gallery you are already on, get a
`200`, and are still not listed on the SSMS one. POST to the host you want to appear on.

**Both dev guides are wrong about the body.** It says to POST the `.vsix` "as the request
body"; doing that returns `500` with

> This request does not have a Content-Type header. Forms are available from requests with bodies like
> POSTs and a form Content-Type of either application/x-www-form-urlencoded or multipart/form-data.

— the server reads `Request.Form`, so `-InFile`/`-Body` with `application/octet-stream` cannot work no
matter what the guide says. That cost a first publish: the release went out and the gallery step warned.
Two consequences are baked into the script and should stay: it builds the multipart body by hand
(PowerShell 5.1 has no `-Form`), and it uses `HttpWebRequest` rather than `Invoke-RestMethod` **so it can
read the response body on failure** — `Invoke-RestMethod` on 5.1 discards everything but
`(500) Internal Server Error`, and that body is the only reason the cause was ever found.

The server reads `extension.vsixmanifest` out of the container for the id, version, display name, tags,
description and icon — so everything on the details page except the README comes from
`source.extension.vsixmanifest`, and `Identity/@Id` is what identifies the listing across uploads. Nothing
is versioned separately on the gallery side; re-uploading the same `Identity/@Version` replaces it, which
makes a retry safe.

Optional query parameters, all set by the script: `repo`, `issuetracker`, `readmeUrl`.

### The manage token

Uploads are authenticated by an `X-Manage-Token` header whose value **we choose** — any string. It is
stored against the extension on first upload and must be sent with every upload afterwards.

**One token per gallery, and they are not interchangeable** — separate databases, separate listings,
separate tokens. Each host mints its own on its own first upload.

**Set it before the first upload.** An untokened first upload makes that gallery mint one and return it in
that single response; miss it and the listing can never be managed or replaced. The script therefore skips
a gallery entirely when its token is unavailable rather than uploading without one — so the first
upload to a *new* gallery only happens once its variable is set, deliberately.

```powershell
# Machine-persistent, so publish-release.ps1 picks them up without -GalleryToken/-SsmsGalleryToken
[Environment]::SetEnvironmentVariable('VSIXGALLERY_TOKEN', '<a long random string>', 'User')
[Environment]::SetEnvironmentVariable('SSMSGALLERY_TOKEN', '<a different long random string>', 'User')
```

Keep them wherever the repo's other secrets live — they are not in the repo, and the only recovery from
losing one is that gallery's management page at `/extension/<id>/manage`, which itself wants the token.

### Uploading outside a release

The upload is the same request every time — there was never a registration step, and the listing was first
created by `publish-to-gallery.ps1` against an already-released container:

```powershell
.\SoluitionDocs\Tools\publish-to-gallery.ps1 -Vsix .\artifacts\SQLExtended-<version>.vsix
.\SoluitionDocs\Tools\publish-to-gallery.ps1 -Vsix .\artifacts\SQLExtended-<version>.vsix -Gallery SsmsGallery
```

Point it at the `.vsix` that was **released**, not a rebuild. A rebuild of the same version is not the same
bytes, and the gallery's download and the GitHub asset for one version should not differ. Don't reach for
`publish-release.ps1 -SkipBuild` for this: it would try to create a GitHub release that already exists.

### The README badge

Both are live, and both are in `README.md`:

```markdown
[![VSIX Gallery](https://www.vsixgallery.com/badge/SQLExtended.f1e2d3c4-a5b6-7890-abcd-ef1234567890.svg)](https://www.vsixgallery.com/extension/SQLExtended.f1e2d3c4-a5b6-7890-abcd-ef1234567890/)
[![SSMS VSIX Gallery](https://ssmsgallery.azurewebsites.net/badge/SQLExtended.f1e2d3c4-a5b6-7890-abcd-ef1234567890.svg)](https://ssmsgallery.azurewebsites.net/extension/SQLExtended.f1e2d3c4-a5b6-7890-abcd-ef1234567890/)
```

Each badge renders that gallery's current version, so it goes stale only if that upload is skipped —
which is the useful part: two badges showing different versions means one host was skipped or failed. A
gallery's ⚙ Actions menu offers the same snippet. **A badge goes in only once its listing exists**, or it
renders as a broken image on the repo's front page; the SSMS one was added right after that host's first
upload, on 2026-09-14.

### Skipping them

`-NoGallery` skips both uploads; `-Draft` implies it, because a gallery upload is public the moment it
lands while a draft release deliberately is not. A gallery failure is a **warning, never a failure** — the
GitHub release is the release, and the warning prints the `publish-to-gallery.ps1` line, with the right
`-Gallery`, to retry that one on its own. The two are independent: one host being down or untokened
neither skips nor fails the other.

---

## Appendix: hosting the feed somewhere else

**Nothing in the extension is tied to GitHub.** `UpdateFeedUrl` is just a URL to a JSON document, so any
host that serves it anonymously over HTTPS will do — an Azure Blob container with public blob access, S3,
a plain web server, GitHub Pages. Only three things have to hold:

- The URL must resolve to the *newest* manifest without an API call. On GitHub that is what
  `releases/latest/download/<name>` gives; elsewhere it means overwriting one fixed path on each release.
- **Upload the `.vsix` before the manifest**, always. The other order leaves a window where the feed
  advertises a version whose download 404s.
- No BOM on the JSON (see above).

An earlier version of this project published to an Azure Blob container from a shared Azure DevOps
pipeline. Those instructions are no longer kept here.
