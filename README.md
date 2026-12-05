# Rarity Desktop Companion

Настольный компаньон Рарити для Windows: WPF-интерфейс, анимированный персонаж, чат с AI, управление рабочим столом, голосовой ввод и озвучка.

## Быстрый запуск из исходников

Требуется Windows и .NET 10 SDK:

```powershell
dotnet restore Rarity.sln
dotnet run --project Rarity.Desktop/Rarity.Desktop.csproj
```

Сборка Release:

```powershell
dotnet publish Rarity.Desktop/Rarity.Desktop.csproj -c Release -r win-x64 --self-contained false -o release/win-x64
```

Для опубликованного приложения нужен [.NET 10 Desktop Runtime для Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). Подробности первого запуска, всех настроек, голоса и рекомендации для слабых ПК — в [руководстве проекта](docs/PROJECT_GUIDE_RU.md).

## Состав

- `Rarity.Core` — контракты AI-инструментов, маршруты перемещения, логика анимации.
- `Rarity.Desktop` — WPF-приложение, чат, настройки, доступ к рабочему столу, голосовые модули.
- `public/assets/characters` — персонажи и их SVG-анимации.
- `.opencode/skills` — навыки навигации и работы с файлами, которые приложение использует при вызове инструментов.

Ключи API, истории диалогов, память, модели и локальные рантаймы не входят в репозиторий. Изображения персонажей остаются в приватном исходном проекте; перед публичной публикацией отдельно проверь лицензию на эти материалы.
