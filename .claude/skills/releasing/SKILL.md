---
name: releasing
description: Build and publish a SQLExtended .vsix release — build-clock version stamping, the version.json update feed, and the guards that keep the assembly, the VSIX manifest and the feed agreeing. Use when cutting, publishing, or debugging a release, or changing the version stamp, publish-release.ps1 or the update check.
---

# Releasing

The `.vsix` is the only distribution — there is no installer. `SoluitionDocs/Tools/publish-release.ps1`
builds it and publishes a GitHub Release with the `version.json` the in-IDE update check polls;
`SoluitionDocs/Deployment.md` is the long form. `-NoPublish` does everything except touch GitHub.

**The build stays local, and that is not a stopgap.** `SQLExtended.csproj` references three SSMS 22
internal assemblies out of the install folder (`SqlWorkbench.Interfaces.dll`, `SQLEditors.dll`,
`Microsoft.SqlServer.GridControl.dll`); a hosted runner has no SSMS. `.github/workflows/ci.yml` therefore
builds and tests `SQLExtended.Tests` only, which works because that project links the platform-free sources
directly. Don't "fix" CI by dropping the reference paths.

**The version is the build clock** (`yyyyMMdd.HHmmss.fff`, computed in `SQLExtended.csproj` when `-p:Version=` is
not passed), and the reason the stamp is centralised is that three consumers have to agree and did not: the
assembly's `FileVersion` (what `UpdateCheckService.GetCurrentVersion` compares the feed against), the `.vsix`
manifest's `Identity/@Version` (what Manage Extensions shows and what an upgrade compares), and
`version.json`. The assembly reported `1.0.0.0` while the manifest said `1.0.19`, so **any** published
release would have read as newer than every installed build — InfoBar, install, InfoBar again, forever, with
no way to stop it but disabling the check. Four things hold it together, and each fails silently without its
guard:

- The `StampVsixVersion` target writes `$(Version)` into the **merged** manifest
  (`$(IntermediateMergedVsixManifest)`, between `MergeVsixManifestFile` and `DetokenizeVsixManifestFile`),
  never the committed `source.extension.vsixmanifest` — so a release build leaves the tree clean and the
  committed manifest is never hand-bumped. `XmlPoke` writes nothing and *says* nothing when its XPath
  matches nothing, which would ship the committed manifest's stale version, so the target reads the value
  back and errors.
- The publish script re-verifies both the built container and the built assembly before uploading. That
  check is the point of the arrangement, not a formality.
- **`FileVersion` is set explicitly to the same literal string.** Left to the SDK it is derived from
  `AssemblyVersion` and would read `2026.1203.1655.19123` while the manifest carries `20261203.165519.123` —
  one release, two values, and the verification above fails after a full build.
- **`AssemblyVersion` is the one value in a different shape.** Assembly metadata stores four 16-bit fields, so
  `20261203` cannot go in it; the csproj re-cuts the same instant as `yyyy.MMdd.HHmm.ssfff`
  (`2026.1203.1655.19123`), every field under 65536. Only `UpdateCheckService.GetCurrentVersion`'s fallback
  reads it, and only when `FileVersion` will not parse. Do not "fix" it to match the manifest: that is a
  `CS7034`.
- **No `v` prefix in an identity.** `VSIXInstaller`, `System.Version` and NuGet all reject it; it lives in
  `InformationalVersion` (`v20261203.165519.123`) and in the release tag.
  `IncludeSourceRevisionInInformationalVersion` is off so that string is exactly the version, not the version
  plus `+<sha>`.

**Two builds in the same hour now differ**, which is why the stamp carries milliseconds: a rebuild is a valid
upgrade and no longer needs a wait or an uninstall. Rebuilding in the same millisecond is the only way to
collide, and `-p:Version=` with a later time is the way out of even that.

**The feed is `releases/latest/download/version.json`, deliberately not the GitHub API.** That path
redirects to the newest published non-prerelease release's asset of that name, so there is no API call and
no 60-per-hour-per-IP rate limit (one corporate NAT shares it), the download host is less often
proxy-blocked than `api.github.com`, and the manifest stays ours — `minRequiredVersion` has no equivalent
in a GitHub release. Drafts and prereleases are invisible to that URL, which is what makes `-Draft` a safe
dry run.

**`version.json` must not carry a BOM.** Json.NET reads a leading U+FEFF as an unexpected character and
throws, and the only report was a `Debug.WriteLine` that isn't compiled into Release — so the update check
would silently never find anything again. The script writes UTF-8 without one (`Set-Content -Encoding utf8`
on PowerShell 5.1 writes one), `FetchManifestAsync` strips it defensively, and that method's failures now
also go to `SQLExtendedLog` for the reason the Diagnostics section gives.

**No extension can silently update itself** — it cannot replace its own loaded assembly, and VSIXInstaller
refuses to touch an extension while the IDE is running. So the InfoBar says to close SSMS first (the Inno
installer used to do that via `CloseApplications`; nothing does now). The one step up is a private gallery
Atom feed under `Tools → Options → Environment → Extensions`, which puts the update in SSMS's own Manage
Extensions → Updates; we don't host such a feed, but a gallery's per-extension one
(`<gallery>/feed/extension/<id>`, **not** the gallery-wide `/feed/`) is one — see below.

**The gallery upload is step 6, and it is not the feed.** It lives in `publish-to-gallery.ps1`, which step 6
calls once per gallery after the GitHub release succeeds; the extension's update check still reads
`version.json` from GitHub and knows nothing about either gallery.

**There are two galleries and they are one codebase over two databases**: `www.vsixgallery.com`
(`-Gallery VsixGallery`, `$env:VSIXGALLERY_TOKEN`) and `ssmsgallery.azurewebsites.net`
(`-Gallery SsmsGallery`, `$env:SSMSGALLERY_TOKEN`), the SSMS-only one the SSMS Extension Manager installs
from. Separate listings, separate manage tokens, and publishing to one lists nothing on the other — hence
a loop and two tokens in step 6, each skipped and retried independently. **The SSMS gallery's dev guide
prints `www.vsixgallery.com` as its endpoint** (it is the parent site's guide with the branding swapped),
so following it literally uploads to the wrong host, returns 200, and lists nothing new. **That upload is `multipart/form-data` with the `.vsix` in a
file field, whatever the gallery's dev guide says** — the guide's "POST the .vsix as the request body"
returns 500 (`This request does not have a Content-Type header…`) because the server reads `Request.Form`,
and it cost a first publish to find out. Hence two things in that script: the multipart body is built by
hand (5.1 has no `-Form`), and `HttpWebRequest` is used instead of `Invoke-RestMethod` so the **response
body** is readable on failure — 5.1 discards all of it but `(500) Internal Server Error`, and that body was
the only thing that identified the cause. Three more things are
load-bearing and all three are why it sits last: uploads are authenticated by an `X-Manage-Token` **we
choose**, and an untokened *first* upload makes that gallery mint one and show it once — so a host is skipped
when neither its `-…Token` parameter nor its env var is set, rather than uploaded to without one and
losing the listing; a gallery upload is public the instant it lands, so `-Draft` skips it too, or a
draft release would advertise the version it is deliberately hiding; and a failed upload is a warning, not
a `Fail`, because the GitHub release is already published by then and must not read as a failed publish.
`SoluitionDocs/Deployment.md` §7 has the rest, including the README badge that is deliberately not in
`README.md` until the first upload exists.

Release notes default to `Build <version>`. **Nothing is auto-extracted from `release-notes.md`** — each
entry there is one unstructured block, so "the first paragraph" is the whole changelog, which is what the
InfoBar's Release notes view would then display.

**There is no `azure-pipelines.yml` in this repo.** An earlier version of this project published the feed
to an Azure Blob container from a shared Azure DevOps pipeline that lives elsewhere; those instructions
were removed when releases moved to GitHub, rather than kept as a second half-true release process naming
internal infrastructure in a public repo. `SoluitionDocs/Deployment.md` closes with what any replacement
host has to guarantee.
