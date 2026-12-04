# SQLExtended.Smoke

Builds every WPF window and user control in `SQLExtended.dll` on a bare STA thread, so a ctor that
throws is caught **without installing the VSIX and without starting SSMS**. Exit code 0 means every
type that could be built, was built.

It exists because two bugs shipped that only a ctor could reveal: the settings dialog threw on
`Window.Title` (a custom `MarkupExtension` returned a `Binding`), and SQL Search's constructor
dereferenced checkboxes the XAML reader had not created yet. Both cost a build, an install and an
SSMS restart to see; here they cost a second.

## Run

```powershell
$env:MSBuildEnableWorkloadResolver='false'
cd D:\MyCode\ToolsPrograming\SQLExtended
dotnet build SQLExtended.slnx -c Release -v q --no-restore `
  '-p:NuGetPackageRoot=C:\Users\xiebc3\.nuget\packages-new\' `
  '-p:SsmsExtDir=..\.scratch\SQLExtended-deploy\SQLExtended'
dotnet build SQLExtended.Smoke\SQLExtended.Smoke.csproj -c Release -v q
SQLExtended.Smoke\bin\Release\net48\SQLExtended.Smoke.exe SQLExtended\bin\Release\net48\SQLExtended.dll
```

Pass no argument and it looks for `SQLExtended\bin\Release\net48\SQLExtended.dll` relative to itself.

## What it does and does not cover

- **Covers:** XAML parses, `StaticResource`/`DynamicResource` resolve, `InitializeComponent` runs, event
  handlers that fire during BAML loading survive (`IsChecked="True"` + `Checked="…"` is exactly the SQL
  Search bug), and named controls are all created before anything counts them.
- **Skips, with a reason, never fails:** anything needing the VS shell — a tool window's package,
  `ThreadHelper`, DTE, `CompareHost`, or an assembly that only ships inside SSMS
  (`Microsoft.SqlServer.GridControl`). A skip is honest information, not a pass.
- **Does not cover:** layout, theming by eye, database round trips, the shell's command tables, or
  whether a command does anything useful. Those need the unit tests (2,236 of them) and, for visual
  questions, a human.

## Fill-in rules for constructors

Tried in order: parameterless; `(string, string)`; `(string, string, string)`; `(string)`; then any ctor
whose parameters are all reference types, filled from each type's static `Current` property or `Load()`
method when it has one, and `null` otherwise. That last rule is what reaches
`SQLExtendedSettingsDialog(SQLExtendedSettings settings)`; a `NullReferenceException` from it is reported
as a skip ("ctor needs a live host value") rather than a failure.