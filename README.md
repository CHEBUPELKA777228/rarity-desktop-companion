![Rarity Desktop]([https://example.com/rarity.png](https://i.imgur.com/3WhT33L.gif))
# Rarity Desktop Companion

A desktop companion featuring Rarity for Windows, with a WPF interface, an animated character, AI-powered chat, desktop interaction, voice input, and speech synthesis.

## Quick Start from Source

Requirements: Windows and the .NET 10 SDK.

```powershell
dotnet restore Rarity.sln
dotnet run --project Rarity.Desktop/Rarity.Desktop.csproj
```

### Release Build

```powershell
dotnet publish Rarity.Desktop/Rarity.Desktop.csproj -c Release -r win-x64 --self-contained false -o release/win-x64
```

The published application requires the [.NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0).

For detailed instructions on the first launch, configuration options, voice setup, and recommendations for lower-end PCs, see the [Project Guide](docs/PROJECT_GUIDE_RU.md).

## Project Structure

- `Rarity.Core` — AI tool contracts, movement routes, and animation logic.
- `Rarity.Desktop` — WPF application, chat, settings, desktop interaction, and voice modules.
- `public/assets/characters` — Character assets and SVG animations.
- `.opencode/skills` — Navigation and file-management skills used by the application when invoking tools.
