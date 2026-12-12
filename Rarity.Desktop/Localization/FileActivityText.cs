namespace Rarity.Desktop.Localization;

internal static class FileActivityText
{
    internal static string Display(string text)
    {
        if (UiText.IsRussian) return text;
        var divider = text.IndexOf(" — ", StringComparison.Ordinal);
        if (divider < 0) return text;
        var label = text[..divider] switch
        {
            "Создан файл" => "Created file",
            "Изменён файл" => "Edited file",
            "Прочитан файл" => "Read file",
            "Перемещён в корзину" => "Moved to Recycle Bin",
            "Скопирован файл" => "Copied file",
            "Переименован файл" => "Renamed file",
            "Перемещён файл" => "Moved file",
            "Удалён файл" => "Deleted file",
            "Просмотрена папка" => "Listed folder",
            "Операция с файлом отклонена" => "File operation denied",
            "Изменение отклонено" => "Edit denied",
            "Запись отклонена" => "Write denied",
            "Удаление отклонено" => "Deletion denied",
            "Не удалось удалить файл" => "Could not delete the file",
            "Ошибка операции с файлом" or "Не удалось выполнить операцию" => "File operation failed",
            "Создание/изменение отклонено" => "File creation or edit denied",
            _ => null
        };
        return label is null ? text : label + text[divider..];
    }
}
