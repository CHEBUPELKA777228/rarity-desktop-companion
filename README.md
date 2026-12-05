# Rarity Desktop Companion

Windows desktop companion built with WPF and .NET 10.

## Run from a clone

1. Install the .NET 10 SDK on Windows.
2. Clone this repository and open its folder.
3. Run `dotnet run --project Rarity.Desktop/Rarity.Desktop.csproj`.

`dotnet build Rarity.sln` builds the app. Character art, animation presets, wake sounds, and the OpenCode skills used by the app are included in this repository.

## First-run setup

AI provider settings and API keys are stored in the current Windows user's `%LOCALAPPDATA%\Rarity\AI` folder. API keys are protected with Windows DPAPI and are not part of the repository. Configure the provider and keys in the app's settings after cloning.

Cloud speech requires the selected provider's API key. Local CosyVoice/RVC speech requires its Python runtime and model files; these are intentionally kept outside Git. Set `RARITY_PYTHON310` to the Python 3.10 executable if it is not inside the configured CosyVoice folder. Select the local model and index paths in speech settings.

Voice recognition uses Vosk. Installation and model setup are documented in [STT_SETUP.md](Rarity.Desktop/Voice/STT_SETUP.md); keep the downloaded Vosk model outside the repository.
