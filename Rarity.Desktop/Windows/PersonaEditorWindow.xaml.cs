using System.Windows;
using System.IO;
using Microsoft.Win32;
using System.Text.Json;
using Rarity.Desktop.Services;

namespace Rarity.Desktop.Windows;

public partial class PersonaEditorWindow : Window
{
    private PersonaProfile profile = PersonaStore.Load();
    public PersonaEditorWindow() { InitializeComponent(); ShowProfile(profile); }
    private void ShowProfile(PersonaProfile p)
    {
        NameBox.Text=p.Name; IdentityBox.Text=p.Identity; PersonalityBox.Text=p.Personality; SpeechStyleBox.Text=p.SpeechStyle;
        ValuesBox.Text=p.Values; InterestsBox.Text=p.Interests; KnowledgeBox.Text=p.Knowledge; RelationshipsBox.Text=p.Relationships;
        RulesBox.Text=p.BehavioralRules; EmotionsBox.Text=p.EmotionalRange;
    }
    private void Save(object sender, RoutedEventArgs e)
    {
        profile = new PersonaProfile { Name=NameBox.Text.Trim(), Identity=IdentityBox.Text.Trim(), Personality=PersonalityBox.Text.Trim(), SpeechStyle=SpeechStyleBox.Text.Trim(), Values=ValuesBox.Text.Trim(), Interests=InterestsBox.Text.Trim(), Knowledge=KnowledgeBox.Text.Trim(), Relationships=RelationshipsBox.Text.Trim(), BehavioralRules=RulesBox.Text.Trim(), EmotionalRange=EmotionsBox.Text.Trim() };
        if (profile.ToSystemPrompt().Length > 12000) { Status.Text="Профиль слишком большой. Ограничение — 12 000 символов."; return; }
        try { PersonaStore.Save(profile); Status.Text="Профиль сохранён; применяется к новым запросам."; }
        catch(Exception ex) { Status.Text="Не удалось сохранить: "+ex.Message; }
    }
    private void Reset(object sender, RoutedEventArgs e) { profile = new(); ShowProfile(profile); Status.Text="Канонический профиль восстановлен в редакторе. Нажмите «Сохранить»."; }
    private void Import(object sender, RoutedEventArgs e)
    {
        var picker=new OpenFileDialog{Filter="Профиль Рарити (*.json)|*.json|Все файлы (*.*)|*.*"};
        if(picker.ShowDialog(this)!=true)return;
        try { var imported=JsonSerializer.Deserialize<PersonaProfile>(File.ReadAllText(picker.FileName)) ?? throw new InvalidDataException("Файл пуст."); if(imported.ToSystemPrompt().Length>12000)throw new InvalidDataException("Профиль превышает лимит 12 000 символов."); profile=imported; ShowProfile(profile); Status.Text="Профиль загружен. Сохраните, чтобы сделать его активным."; }
        catch(Exception ex){Status.Text="Не удалось импортировать: "+ex.Message;}
    }
    private void Export(object sender, RoutedEventArgs e)
    {
        Save(this,new RoutedEventArgs());
        var picker=new SaveFileDialog{Filter="Профиль Рарити (*.json)|*.json",FileName=(NameBox.Text.Trim().Length>0?NameBox.Text.Trim():"rarity-persona")+".json"};
        if(picker.ShowDialog(this)!=true)return;
        try { File.WriteAllText(picker.FileName,JsonSerializer.Serialize(profile,new JsonSerializerOptions{WriteIndented=true})); Status.Text="Профиль экспортирован."; }
        catch(Exception ex){Status.Text="Не удалось экспортировать: "+ex.Message;}
    }
}
