global using Rarity.Desktop.Localization;

using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Data;
using System.Windows.Markup;

namespace Rarity.Desktop.Localization;

public sealed class UiText : INotifyPropertyChanged
{
    public static UiText Current { get; } = new();
    private static readonly Lazy<Dictionary<string, string[]>> Labels = new(() =>
    {
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream("Rarity.Desktop.Localization.Labels.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream)!;
    });

    public string this[string key] => Labels.Value.TryGetValue(key, out var labels) ? labels[IsRussian ? 1 : 0] : key;
    public static bool IsRussian => DisplayPreferences.Current.Language == "ru";
    public string Language => DisplayPreferences.Current.Language;
    public static string L(string english, string russian) => IsRussian ? russian : english;
    public static string F(FormattableString russian, string english) =>
        string.Format(CultureInfo.CurrentCulture, IsRussian ? russian.Format : english, russian.GetArguments());
    public event PropertyChangedEventHandler? PropertyChanged;

    internal static void ApplyLanguage()
    {
        var culture = CultureInfo.GetCultureInfo(IsRussian ? "ru-RU" : "en-US");
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
        Current.PropertyChanged?.Invoke(Current, new PropertyChangedEventArgs("Item[]"));
        Current.PropertyChanged?.Invoke(Current, new PropertyChangedEventArgs(nameof(Language)));
    }

    public static Binding Label(string key) => new($"[{key}]") { Source = Current, Mode = BindingMode.OneWay };

    internal static string Name(string value) => value switch
    {
        "rarity" => L("Rarity", "Рарити"),
        "Idle" or "idle" => L("Idle", "Покой"),
        "Walk" or "walk" => L("Walk", "Ходьба"),
        "Sleep" => L("Sleep", "Сон"),
        "Sit" => L("Sit", "Сидеть"),
        "Lie Down" => L("Lie down", "Лечь"),
        "Interact" => L("Interact", "Взаимодействие"),
        "Dance" => L("Dance", "Танец"),
        "Talk" => L("Talk", "Речь"),
        "＋ Добавить персонажа…" => L("＋ Add character…", value),
        "Без движения" => L("No motion", value),
        "Покачивание" => L("Sway", value),
        "Дыхание" => L("Breathing", value),
        "Обычная деталь" => L("Artwork", value),
        "Рог" => L("Horn", value),
        "Голова" => L("Head", value),
        "Первый глаз" => L("First eye", value),
        "Второй глаз" => L("Second eye", value),
        "Зрачок первого глаза" => L("First pupil", value),
        "Зрачок второго глаза" => L("Second pupil", value),
        "Рот" => L("Mouth", value),
        "Хвост" => L("Tail", value),
        "Грива" => L("Mane", value),
        "Туловище" => L("Body", value),
        "Шея" => L("Neck", value),
        "Тень" => L("Shadow", value),
        "Задняя нога · дальняя" => L("Far hind leg", value),
        "Задняя нога · ближняя" => L("Near hind leg", value),
        "Передняя нога · дальняя" => L("Far front leg", value),
        "Передняя нога · ближняя" => L("Near front leg", value),
        "Тело, голова и задняя грива" => L("Body, head, and back mane", value),
        "Грива · передняя" => L("Front mane", value),
        "Общее" => L("General", value),
        "Пользователь" => L("User", value),
        _ when !IsRussian && value.StartsWith("Группа ", StringComparison.Ordinal) && int.TryParse(value.AsSpan(7), out _) => "Group " + value[7..],
        _ when !IsRussian && value.StartsWith("Фигура ", StringComparison.Ordinal) && int.TryParse(value.AsSpan(7), out _) => "Shape " + value[7..],
        _ when !IsRussian && value.StartsWith("Объект ", StringComparison.Ordinal) && int.TryParse(value.AsSpan(7), out _) => "Object " + value[7..],
        _ => value
    };

    public static MultiBinding NameBinding(Binding value) => new()
    {
        Mode = BindingMode.OneWay,
        Converter = NameConverter.Instance,
        Bindings = { value, new Binding(nameof(Language)) { Source = Current } }
    };

    private sealed class NameConverter : IMultiValueConverter
    {
        internal static NameConverter Instance { get; } = new();
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) => values[0] switch
        {
            Services.Conversation chat => chat.DisplayTitle,
            string value => Name(value),
            _ => ""
        };

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

[MarkupExtensionReturnType(typeof(object))]
public sealed class LabelExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => UiText.Label(key).ProvideValue(serviceProvider);
}

[MarkupExtensionReturnType(typeof(object))]
public sealed class NameExtension : MarkupExtension
{
    public NameExtension() { }
    public NameExtension(string path) => Path = path;
    public string Path { get; set; } = ".";
    public override object ProvideValue(IServiceProvider serviceProvider) => UiText.NameBinding(new Binding(Path)).ProvideValue(serviceProvider);
}
