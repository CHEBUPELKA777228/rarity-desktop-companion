namespace Rarity.Desktop.Localization;

internal static class FileActivityText
{
    internal static string Clarify(string text) => UiText.IsRussian || !System.Text.RegularExpressions.Regex.IsMatch(text, "[а-яА-Я]") ? text :
        text.Contains("конечный") ? "Quote both paths, for example: copy file \"a.txt\" to \"b.txt\"." :
        text.Contains("500") ? "Keep the path under 501 characters." :
        text.Contains("записать") ? "Include the text after the file name, for example: edit file notes.txt: new text." :
        "Specify the exact file name or path in an allowed folder.";

    internal static string Error(string text)
    {
        if (UiText.IsRussian || !System.Text.RegularExpressions.Regex.IsMatch(text, "[а-яА-Я]")) return text;
        if (text.Contains("отмен")) return "Canceled.";
        if (text.Contains("уже существует") || text.Contains("уже занято")) return "That name is already in use.";
        if (text.Contains("совпадает") || text.Contains("oldString")) return "Specify a unique text match or check both file paths.";
        if (text.Contains("не найден")) return "File or folder not found.";
        if (text.Contains("после записи")) return "The write completed, but verification failed. Check the file before retrying.";
        if (text.Contains("изменил")) return "The file or folder changed. Check the current version before retrying.";
        if (text.Contains("МБ")) return "Text files must be 1 MB or smaller.";
        if (text.Contains("UTF-8")) return "Choose a UTF-8 text file.";
        if (text.Contains("дисками")) return "Moving between drives is unavailable. Request a copy instead.";
        return "File operation blocked. Check the path, allowed folders and permissions.";
    }

    internal static string Display(string text)
    {
        if (UiText.IsRussian) return text;
        var divider = text.IndexOf(" — ", StringComparison.Ordinal);
        if (divider < 0) return text;
        var label = text[..divider] switch
        {
            "Поиск файлов" => "Searched file names",
            "Поиск по содержимому" => "Searched file contents",
            "Поиск отклонён" => "Search denied",
            "Отмена" => "Canceled",
            "Запись выполнена, проверка не пройдена" => "Write completed but verification failed",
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
        var detail = text[divider..];
        if (label == "Listed folder")
            detail = System.Text.RegularExpressions.Regex.Replace(detail, @"\(показано (\d+) элементов\)$", "($1 shown)");
        return label is null ? text : label + detail;
    }
}
