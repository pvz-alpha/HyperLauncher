# HyperLauncher

A native reimplementation of the Hypergryph game launcher for Windows, in C# on .NET 10 and
Avalonia 12. It covers the same feature surface as the original — game catalogue, download,
install, verify, repair, launch, account, announcements, settings — with an original UI rather
than a pixel copy.

The original is a Qt 5 shell hosting a QtWebEngine view that renders a React app, and ships a
114 MB `Qt5WebEngineCore.dll` to draw its own chrome. This one is native throughout: it publishes
as a **Native AOT** image of about **60 MB** including Skia and ANGLE, and starts without a
JIT or a second HTML engine.

## Layout

| Project | What it is |
|---|---|
| `HyperSDK` | Class library. Everything that is not UI: HTTP client, download engine, install/patch/verify, settings, localisation, game registry and process launching, account session, platform interop. **Never references Avalonia.** |
| `HyperLauncher` | The Avalonia application. Views, view-models, themes, assets. |

`HyperSDK/Abstractions/` holds every service interface. The UI depends on those and nothing else,
which is what lets `HyperSDK/Fakes/` substitute an entire working launcher — a three-game
catalogue, a scripted download that animates through the progress states — with no network and no
install. That is also the design-time data.

## Building

```
dotnet build HyperLauncher.slnx -c Debug
dotnet run --project HyperLauncher
```

Native AOT:

```
dotnet publish HyperLauncher\HyperLauncher.csproj -r win-x64 -c Release /p:PublishAot=true
```

Requires the .NET 10 SDK. Windows x64 only, by design — no other platform is supported or
attempted.

## Dependencies

| Package | Version |
|---|---|
| Avalonia, Avalonia.Desktop, Avalonia.Themes.Fluent, Avalonia.Fonts.Inter | 12.1.0 |
| ReactiveUI.Avalonia | 12.0.3 (brings ReactiveUI 23.2.28) |
| Microsoft.Extensions.DependencyInjection | 10.0.0 |
| System.Reactive | 6.0.1 |
| System.Security.Cryptography.ProtectedData | 10.0.0 |

## Constraints that shape the code

These are not preferences. Breaking one of them fails the build, or worse, fails silently at
runtime in a published image.

1. **Native AOT.** No reflection, no `Activator.CreateInstance`, no reflection-based JSON.
   `JsonSerializerIsReflectionEnabledByDefault` is off, so a reflection serialiser throws at
   runtime rather than failing to compile. `[LibraryImport]`, never `[DllImport]`. COM needs
   `[GeneratedComInterface]` with ComWrappers; built-in COM interop is switched off.
2. **`IL2xxx`/`IL3xxx` are build errors on our own code** and warnings on everyone else's. The
   split is deliberate and took some doing — see `Directory.Build.props`.
3. **Compiled bindings only.** Every view needs `x:DataType`. Reflection bindings fail under AOT.
   There is no `ViewLocator`; view selection is an explicit `switch`.
4. **The composition root uses explicit factory lambdas.** `HyperLauncher/Composition/AppHost.cs`
   never lets the container reflect over a constructor. If you add a service, write the `new`.
5. **The network is optional.** The launcher starts, renders and navigates with no connectivity
   and no account. Every remote fetch has a cached or empty fallback, and empty is the normal
   case — the backend routinely omits payload keys entirely, so every DTO property is nullable.
6. **No hardcoded user-facing strings.** Everything goes through `ILocalizationService`; keys are
   constants in `HyperSDK.Localization.L`. Fourteen locales.

`Temp/handoff/BUILD-RULES.md` is required reading before writing code here. It documents the
non-obvious traps that have actually cost time — several APIs moved in these package versions,
and a few failures only appear at runtime after compiling clean.

## Where the knowledge is

`Temp/` is a research workspace, not part of the build.

| Path | Contents |
|---|---|
| `Temp/ARCHITECTURE.md` | The synthesis. Start here. |
| `Temp/UI-DESIGN.md` | The design direction and the layout, measured rather than guessed. |
| `Temp/findings/` | ~20 reports from reverse-engineering the original and from each implementation area. |
| `Temp/handoff/` | Build rules, contracts, and decisions made during construction. |

The original was analysed statically, read-only, with IDA. Nothing in this repository requires or
redistributes any part of it.

## Status

Builds clean with zero warnings, runs, and publishes under Native AOT. The service graph is real
end to end — settings persist, the registry finds installed games on disk, and the content
resolver reaches production and returns real manifests. Each area's report carries an explicit
"Unknowns" section listing what its author could not verify; those are the honest edges.
