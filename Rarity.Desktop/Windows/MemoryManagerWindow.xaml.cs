using System.Windows;
using System.Windows.Controls;
using Rarity.Desktop.Services;

namespace Rarity.Desktop.Windows;

public partial class MemoryManagerWindow : Window
{
    private readonly MemoryStore store = new();
    public MemoryManagerWindow() { InitializeComponent(); EnabledBox.IsChecked=store.Settings.Enabled; AutoSaveBox.IsChecked=store.Settings.AutoSave; Refresh(this, new RoutedEventArgs()); }
    private void PersistSettings() => store.SaveSettings(new MemorySettings { Enabled = EnabledBox.IsChecked == true, AutoSave = AutoSaveBox.IsChecked == true });
    private void OnSettingsChanged(object sender, RoutedEventArgs e) { PersistSettings(); Status.Text = UiText.L("Memory settings saved.", "Настройки памяти сохранены."); }
    private void Refresh(object sender, RoutedEventArgs e) { PersistSettings(); Items.ItemsSource=store.List(SearchBox.Text); Status.Text=UiText.F($"Воспоминаний: {Items.Items.Count}", "Memories: {0}"); }
    private void Add(object sender, RoutedEventArgs e)
    {
        var editor = new MemoryEditWindow { Owner=this, Title=UiText.L("Add a memory", "Добавить воспоминание") };
        if (editor.ShowDialog()!=true) return;
        try { store.Add(editor.MemoryText, editor.Category, editor.Priority); Refresh(this,new RoutedEventArgs()); }
        catch(Exception ex) { Status.Text=ex.Message; }
    }
    private void Edit(object sender, RoutedEventArgs e)
    {
        if (Items.SelectedItem is not MemoryItem item) return;
        var editor = new MemoryEditWindow(item) { Owner=this, Title=UiText.L("Edit memory", "Изменить воспоминание") };
        if(editor.ShowDialog()!=true)return;
        store.Update(item with { Text=editor.MemoryText, Category=editor.Category, Priority=editor.Priority }); Refresh(this,new RoutedEventArgs());
    }
    private void Delete(object sender, RoutedEventArgs e) { if(Items.SelectedItem is MemoryItem item) { store.Delete(item.Id); Refresh(this,new RoutedEventArgs()); } }
    private void Clear(object sender, RoutedEventArgs e) { if(Rarity.Desktop.Services.ThemedDialog.Show(this,UiText.L("Delete all saved memories?", "Удалить все сохранённые воспоминания?"),UiText.L("Memory", "Память"),MessageBoxButton.YesNo,MessageBoxImage.Warning)==MessageBoxResult.Yes) { store.Clear(); Refresh(this,new RoutedEventArgs()); } }
}

internal sealed class MemoryEditWindow : Window
{
    private readonly TextBox category = new() { Margin=new Thickness(0,5,0,14), Padding=new Thickness(9,7,9,7) };
    private readonly TextBox content = new() { Margin=new Thickness(0,5,0,14), Padding=new Thickness(9,7,9,7), AcceptsReturn=true, TextWrapping=TextWrapping.Wrap, MinHeight=120, VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
    private readonly ComboBox priority = new() { Margin=new Thickness(0,5,0,18), Padding=new Thickness(9,7,9,7), ItemsSource=new[]{0,1,2,3} };
    public string Category => category.Text.Trim(); public string MemoryText => content.Text.Trim(); public int Priority => priority.SelectedItem is int i ? i : 1;
    private static TextBlock Caption(string text) => new() { Text = text, Style = (Style)Application.Current.FindResource("LabelText") };
    public MemoryEditWindow(MemoryItem? item=null)
    {
        Width=480; SizeToContent=SizeToContent.Height; ResizeMode=ResizeMode.NoResize; ShowInTaskbar=false; WindowStartupLocation=WindowStartupLocation.CenterOwner;
        Background=(System.Windows.Media.Brush)Application.Current.FindResource("CanvasBrush"); Foreground=(System.Windows.Media.Brush)Application.Current.FindResource("TextBrush");
        FontFamily=new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI"); FontSize=13;
        var root=new StackPanel { Margin=new Thickness(22,20,22,20) };
        root.Children.Add(Caption(UiText.L("Category", "Категория"))); category.Text=item?.Category ?? "Общее"; root.Children.Add(category);
        root.Children.Add(Caption(UiText.L("Memory text", "Текст воспоминания"))); content.Text=item?.Text ?? ""; root.Children.Add(content);
        root.Children.Add(Caption(UiText.L("Priority (0–3)", "Приоритет (0–3)"))); priority.SelectedItem=item?.Priority ?? 1; root.Children.Add(priority);
        var actions=new StackPanel { Orientation=Orientation.Horizontal, HorizontalAlignment=HorizontalAlignment.Right };
        var cancel=new Button{Content=UiText.L("Cancel", "Отмена"),Padding=new Thickness(14,6,14,6),Margin=new Thickness(0,0,8,0),IsCancel=true};
        var save=new Button{Content=UiText.L("Save", "Сохранить"),Style=(Style)Application.Current.FindResource("PrimaryButton"),Padding=new Thickness(18,6,18,6),IsDefault=true};
        save.Click+=(_,_)=>{ if(string.IsNullOrWhiteSpace(content.Text)){Rarity.Desktop.Services.ThemedDialog.Show(this,UiText.L("Enter some text.", "Введите текст."));return;} DialogResult=true;};
        actions.Children.Add(cancel); actions.Children.Add(save); root.Children.Add(actions); Content=root;
    }
}
