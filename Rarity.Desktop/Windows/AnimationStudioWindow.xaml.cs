using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Rarity.Desktop.Animation;
using Rarity.Core.Animation;
using Rarity.Desktop.Rendering;
using SkiaSharp;
using Svg.Skia;

namespace Rarity.Desktop.Windows;

public partial class AnimationStudioWindow : Window
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private static AnimationStudioWindow? _instance;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly string _userRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rarity");
    private readonly List<CharacterEntry> _characters = [];
    private readonly FrameAnimationPlayer _player = new();
    private CharacterScene? _baseScene;
    private List<FrameAsset> _previewFrames = [];
    private ClipEntry? _selectedClip;
    private ClipManifest? _manifest;
    private string? _manifestPath;
    private JsonObject? _walkManifestDocument;
    private string? _walkLayerSelection;
    private bool _builtInWalkSelected;
    private bool _builtInWalkPaused;
    private bool _draggingWalkLayer;
    private Point _lastPreviewPointer;
    private Point _layerDragStart;
    private double _previousTick;
    private bool _loadingSelection;

    private AnimationStudioWindow()
    {
        InitializeComponent();
        RestoreStudioBounds();
        _timer.Tick += OnTimerTick;
        Preview.MouseLeftButtonDown += OnPreviewMouseDown;
        Preview.MouseMove += OnPreviewMouseMove;
        Preview.MouseLeftButtonUp += OnPreviewMouseUp;
        LayerList.PreviewMouseLeftButtonDown += OnLayerDragStart;
        LayerList.PreviewMouseMove += OnLayerDragMove;
        LayerList.Drop += OnLayerDrop;
        LoadCharacters();
        if (CharacterPicker.Items.Count > 0) CharacterPicker.SelectedIndex = 0;
        Closed += (_, _) =>
        {
            _timer.Stop();
            DisposePreviewFrames();
            _baseScene?.Dispose();
            _baseScene = null;
            if (ReferenceEquals(_instance, this)) _instance = null;
        };
    }

    public static void OpenOrActivate()
    {
        if (_instance is { IsVisible: true } current)
        {
            if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
            current.Activate();
            return;
        }
        _instance = new AnimationStudioWindow();
        _instance.Show();
        _instance.Activate();
    }

    private void LoadCharacters()
    {
        _characters.Clear();
        var builtInRoot = ResolveBuiltInCharactersRoot();
        if (Directory.Exists(builtInRoot))
        foreach (var directory in Directory.GetDirectories(builtInRoot))
        {
            var manifest = Path.Combine(directory, "character.json");
            if (!File.Exists(manifest)) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                var id = document.RootElement.TryGetProperty("id", out var idValue)
                    ? idValue.GetString() ?? Path.GetFileName(directory) : Path.GetFileName(directory);
                var folderId = Path.GetFileName(directory);
                if (folderId.Equals("placeholder", StringComparison.OrdinalIgnoreCase)) continue;
                _characters.Add(new(folderId, document.RootElement.TryGetProperty("name", out var nameValue)
                    ? nameValue.GetString() ?? id : id, directory));
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
        }

        var userCharacters = Path.Combine(_userRoot, "Characters");
        if (Directory.Exists(userCharacters))
        foreach (var directory in Directory.GetDirectories(userCharacters))
        {
            var manifest = Path.Combine(directory, "character.json");
            if (!File.Exists(manifest)) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                var id = document.RootElement.TryGetProperty("id", out var idValue)
                    ? idValue.GetString() ?? Path.GetFileName(directory) : Path.GetFileName(directory);
                var name = document.RootElement.TryGetProperty("name", out var nameValue)
                    ? nameValue.GetString() ?? id : id;
                _characters.Add(new(Path.GetFileName(directory), name, directory));
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
        }
        CharacterPicker.ItemsSource = _characters;
        CharacterPicker.DisplayMemberPath = nameof(CharacterEntry.Name);
    }

    private static string ResolveBuiltInCharactersRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var projectAssets = Path.Combine(directory.FullName, "public", "assets", "characters");
            if (Directory.Exists(projectAssets)) return projectAssets;
        }
        return Path.Combine(AppContext.BaseDirectory, "assets", "characters");
    }

    private void OnCharacterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSelection || CharacterPicker.SelectedItem is not CharacterEntry character) return;
        _timer.Stop();
        _player.Stop();
        DisposePreviewFrames();
        _selectedClip = null;
        _builtInWalkSelected = false;
        _walkManifestDocument = null;
        LayerList.ItemsSource = null;
        SetLayerEditorEnabled(false);
        _manifest = null;
        _manifestPath = null;
        _walkLayerSelection = null;
        NameBox.Text = string.Empty;
        StatePicker.SelectedIndex = 0;
        FpsBox.Text = "24";
        LoopBox.IsChecked = true;
        _baseScene?.Dispose();
        _baseScene = null;
        try { _baseScene = CharacterScene.Load(character.Root); }
        catch (Exception ex) { FooterStatus.Text = $"Предпросмотр персонажа недоступен: {ex.Message}"; }
        LoadClipLibrary(character);
        PreviewStatus.Text = character.Name;
        FrameReadout.Text = "Нет выбранного клипа";
        TimeReadout.Text = string.Empty;
        Playhead.Minimum = 0;
        Playhead.Maximum = 0;
        PlayButton.Content = "▶";
        FooterStatus.Text = $"Новые клипы хранятся отдельно в {Path.Combine(_userRoot, "Characters", character.Id)}";
        Preview.InvalidateVisual();
    }

    private void LoadClipLibrary(CharacterEntry character)
    {
        var entries = new List<ClipEntry>();
        var userAnimations = Path.Combine(_userRoot, "Characters", character.Id, "Animations");
        if (Directory.Exists(userAnimations))
        foreach (var manifestPath in Directory.GetFiles(userAnimations, "manifest.json", SearchOption.AllDirectories))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<ClipManifest>(File.ReadAllText(manifestPath), JsonOptions);
                if (manifest is { Frames.Count: > 0 }) entries.Add(new(manifest.Name, manifest.State, manifestPath, manifest));
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
        }
        foreach (var (walkPath, direction) in GetCharacterWalkManifestPaths(character.Root))
        {
            if (!File.Exists(walkPath)) continue;
            try
            {
                using var walkDocument = JsonDocument.Parse(File.ReadAllText(walkPath));
                var walkRoot = walkDocument.RootElement;
                var name = direction switch { -1 => "Walk влево", 1 => "Walk вправо", _ => "Walk (встроенная)" };
                entries.Add(new ClipEntry(name, "Walk", walkPath, new ClipManifest
                {
                    Id = "walk", Name = "Walk", State = "Walk", Type = "LayerAnimation",
                    FramesPerSecond = walkRoot.TryGetProperty("frame_rate", out var rate) ? rate.GetDouble() : 8,
                    Loop = !walkRoot.TryGetProperty("loop", out var loop) || loop.GetBoolean()
                }, IsBuiltInWalk: true, WalkDirection: direction));
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
        }
        ClipList.ItemsSource = entries.OrderBy(entry => entry.State).ThenBy(entry => entry.Name).ToArray();
        ClipList.DisplayMemberPath = nameof(ClipEntry.DisplayName);
    }

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        if (CharacterPicker.SelectedItem is not CharacterEntry character) return;
        var dialog = new OpenFileDialog
        {
            Title = "Выберите кадры анимации в правильном порядке",
            Filter = "Кадры PNG или SVG|*.png;*.svg|PNG|*.png|SVG|*.svg",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var files = SortFrames(dialog.FileNames);
            if (files.Length == 0) throw new InvalidDataException("Не выбраны кадры PNG или SVG.");
            var extensions = files.Select(path => Path.GetExtension(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (extensions.Length != 1) throw new InvalidDataException("В одном клипе смешивать PNG и SVG нельзя.");
            var size = ValidateAndMeasureFrames(files, extensions[0]);
            if (!double.TryParse(FpsBox.Text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var fps) || fps <= 0 || fps > 120)
                throw new InvalidDataException("Укажи FPS от 0 до 120.");
            var clipName = string.IsNullOrWhiteSpace(NameBox.Text) ? Path.GetFileName(Path.GetDirectoryName(files[0])) : NameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(clipName)) clipName = "Imported Animation";
            var state = GetSelectedState();
            var clipId = $"{Slug(clipName)}-{Guid.NewGuid():N}";
            var destination = Path.Combine(_userRoot, "Characters", character.Id, "Animations", clipId);
            var frameDirectory = Path.Combine(destination, "frames");
            Directory.CreateDirectory(frameDirectory);
            var frameList = new List<ClipFrame>();
            for (var index = 0; index < files.Length; index++)
            {
                var extension = extensions[0].ToLowerInvariant();
                var fileName = $"frame-{index + 1:0000}{extension}";
                File.Copy(files[index], Path.Combine(frameDirectory, fileName));
                frameList.Add(new($"frames/{fileName}"));
            }
            var manifest = new ClipManifest
            {
                Id = clipId, Name = clipName, State = state, Type = "WholeCharacter",
                Width = size.Width, Height = size.Height, FramesPerSecond = fps,
                Loop = LoopBox.IsChecked == true, PlaybackSpeed = 1, Priority = 0,
                Interruptible = true, Frames = frameList,
            };
            var manifestPath = Path.Combine(destination, "manifest.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions));
            LoadClipLibrary(character);
            var imported = ((IEnumerable<ClipEntry>)ClipList.ItemsSource!).First(entry => entry.ManifestPath == manifestPath);
            ClipList.SelectedItem = imported;
            FooterStatus.Text = $"Импортировано {files.Length} кадров ({size.Width}×{size.Height}, {fps:0.##} FPS). Исходники не изменены.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Rarity.Desktop.Services.ThemedDialog.Show(this, ex.Message, "Не удалось импортировать кадры", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnReplaceWalkFromSvg(object sender, RoutedEventArgs e)
    {
        if (CharacterPicker.SelectedItem is not CharacterEntry character) return;
        var dialog = new OpenFileDialog
        {
            Title = "Выберите все SVG-кадры новой ходьбы",
            Filter = "SVG-кадры Animate|*.svg",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (!double.TryParse(FpsBox.Text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var fps) || fps <= 0 || fps > 120)
                throw new InvalidDataException("Укажи FPS от 1 до 120.");
            var destination = CreateWalkImportDirectory(character.Root);
            var manifestPath = AnimateLayerImporter.ImportStageSequence(dialog.FileNames, destination, frameRate: fps);
            InstallImportedWalk(character, manifestPath);
            FooterStatus.Text = $"Walk заменён: {dialog.FileNames.Length} SVG-кадров разобраны на слои. Исходная версия сохранена.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Xml.XmlException)
        {
            Rarity.Desktop.Services.ThemedDialog.Show(this, ex.Message, "Не удалось заменить Walk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnImportAnimateFla(object sender, RoutedEventArgs e)
    {
        if (CharacterPicker.SelectedItem is not CharacterEntry character) return;
        var dialog = new OpenFileDialog
        {
            Title = "Выберите файл Adobe Animate",
            Filter = "Adobe Animate project|*.fla",
            Multiselect = false,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        var exportDirectory = Path.Combine(_userRoot, "AnimateImports", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(exportDirectory);
        var scriptPath = Path.Combine(exportDirectory, "export-layers.jsfl");
        try
        {
            File.WriteAllText(scriptPath, CreateAnimateExportScript(dialog.FileName, exportDirectory));
            FooterStatus.Text = "Animate экспортирует кадры. Если появится окно подтверждения JSFL, выбери «Выполнить как команду» и нажми OK.";
            var exportedFrames = await Task.Run(() => RunAnimateSvgExport(scriptPath, exportDirectory));
            var destination = CreateWalkImportDirectory(character.Root);
            var manifestPath = AnimateLayerImporter.ImportStageSequence(exportedFrames, destination);
            InstallImportedWalk(character, manifestPath);
            FooterStatus.Text = $"Walk импортирован из FLA: {exportedFrames.Length} кадров разобраны на редактируемые слои.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Xml.XmlException or InvalidOperationException)
        {
            Rarity.Desktop.Services.ThemedDialog.Show(this, ex.Message, "Не удалось импортировать FLA", MessageBoxButton.OK, MessageBoxImage.Warning);
            FooterStatus.Text = "Импорт FLA не завершён.";
        }
    }

    private static string CreateAnimateExportScript(string flaPath, string outputDirectory)
    {
        var flaUri = new Uri(Path.GetFullPath(flaPath)).AbsoluteUri;
        var outputUri = new Uri(Path.GetFullPath(outputDirectory) + Path.DirectorySeparatorChar).AbsoluteUri;
        var logUri = new Uri(Path.Combine(Path.GetFullPath(outputDirectory), "run.log")).AbsoluteUri;
        return $$"""
            var logUri = {{JsonSerializer.Serialize(logUri)}};
            function log(value) { FLfile.write(logUri, String(value), true); }
            try {
              var doc = fl.openDocument({{JsonSerializer.Serialize(flaUri)}});
              if (!doc) throw new Error("Animate could not open the FLA file.");
              var timeline = doc.getTimeline();
              var frameCount = timeline.frameCount;
              var layers = timeline.layers;
              log("layers=" + layers.length + ";frames=" + frameCount + ";fps=" + doc.frameRate + ";width=" + doc.width + ";height=" + doc.height + "\n");
              var folderUri = {{JsonSerializer.Serialize(outputUri)}};
              FLfile.createFolder(folderUri);
              for (var frame = 0; frame < frameCount; frame++) {
                timeline.currentFrame = frame;
                var frameUri = folderUri + "frame_" + ("0000" + (frame + 1)).slice(-4);
                doc.exportSVG(frameUri, true, true);
              }
              log("DONE\n");
              doc.close(false);
            } catch (error) {
              log("ERROR: " + error + "\n");
            }
            """;
    }

    private static string[] RunAnimateSvgExport(string scriptPath, string exportDirectory)
    {
        var animate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Adobe", "Adobe Animate 2024", "Animate.exe");
        if (!File.Exists(animate)) throw new FileNotFoundException("Не найден Adobe Animate 2024.", animate);
        var startInfo = new ProcessStartInfo(animate) { UseShellExecute = false, CreateNoWindow = true };
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.ArgumentList.Add("-AlwaysRunJSFL");
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Animate не запустился.");
        var logPath = Path.Combine(exportDirectory, "run.log");
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromMinutes(5))
        {
            if (File.Exists(logPath))
            {
                var log = File.ReadAllText(logPath);
                if (log.Contains("ERROR:", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(log[(log.IndexOf("ERROR:", StringComparison.OrdinalIgnoreCase))..].Trim());
                if (log.Contains("DONE", StringComparison.Ordinal))
                {
                    var frames = Directory.GetFiles(exportDirectory, "frame_*.svg")
                        .OrderBy(path => Regex.Replace(Path.GetFileName(path), @"\d+", match => match.Value.PadLeft(12, '0')),
                            StringComparer.OrdinalIgnoreCase).ToArray();
                    if (frames.Length == 0) throw new InvalidDataException("Animate не создал SVG-кадры.");
                    return frames;
                }
            }
            Thread.Sleep(500);
        }
        throw new TimeoutException("Animate не закончил экспорт за 5 минут. Убедись, что окно запуска JSFL подтверждено.");
    }

    private string CreateWalkImportDirectory(string characterRoot)
    {
        var folder = $"walk_import_{DateTime.Now:yyyyMMdd_HHmmss}";
        var destination = Path.Combine(characterRoot, "animations", folder);
        Directory.CreateDirectory(destination);
        return destination;
    }

    private void InstallImportedWalk(CharacterEntry character, string manifestPath)
    {
        var characterManifestPath = Path.Combine(character.Root, "character.json");
        var characterDocument = JsonNode.Parse(File.ReadAllText(characterManifestPath))?.AsObject()
            ?? throw new InvalidDataException("Не удалось прочитать character.json.");
        var backupDirectory = Path.Combine(_userRoot, "Backups");
        Directory.CreateDirectory(backupDirectory);
        var backup = Path.Combine(backupDirectory, $"{character.Id}-character-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        File.Copy(characterManifestPath, backup, overwrite: true);
        var relative = Path.GetRelativePath(character.Root, manifestPath).Replace('\\', '/');
        characterDocument["animate_walk"] = relative;
        if (characterDocument["source_animations"] is JsonObject sourceAnimations && sourceAnimations["walk"] is JsonObject walk)
            walk["frame_rate"] = JsonNode.Parse(File.ReadAllText(manifestPath))?["frame_rate"]?.DeepClone();
        File.WriteAllText(characterManifestPath, characterDocument.ToJsonString(JsonOptions));
        _timer.Stop();
        _baseScene?.Dispose();
        _baseScene = null;
        LoadClipLibrary(character);
        var walkEntry = ((IEnumerable<ClipEntry>)ClipList.ItemsSource!).First(entry => entry.IsBuiltInWalk && entry.WalkDirection == 0);
        ClipList.SelectedItem = null;
        ClipList.SelectedItem = walkEntry;
    }

    private static IReadOnlyList<(string Path, int Direction)> GetCharacterWalkManifestPaths(string characterRoot)
    {
        var path = Path.Combine(characterRoot, "character.json");
        var manifests = new List<(string, int)>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.TryGetProperty("animate_walk", out var property) && property.GetString() is { } relative)
                manifests.Add((Path.GetFullPath(Path.Combine(characterRoot, relative)), 0));
            if (document.RootElement.TryGetProperty("walk_directions", out var directions))
            {
                if (directions.TryGetProperty("left", out var left) && left.GetString() is { } leftPath)
                    manifests.Add((Path.GetFullPath(Path.Combine(characterRoot, leftPath)), -1));
                if (directions.TryGetProperty("right", out var right) && right.GetString() is { } rightPath)
                    manifests.Add((Path.GetFullPath(Path.Combine(characterRoot, rightPath)), 1));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        if (manifests.Count == 0)
            manifests.Add((Path.Combine(characterRoot, "animations", "animate_walk", "manifest.json"), 0));
        return manifests;
    }

    private static string[] SortFrames(IEnumerable<string> paths) => paths
        .Where(path => Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                       Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase))
        .OrderBy(path => Regex.Replace(Path.GetFileNameWithoutExtension(path), @"\d+", match => match.Value.PadLeft(12, '0')), StringComparer.OrdinalIgnoreCase)
        .ThenBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();

    private static (int Width, int Height) ValidateAndMeasureFrames(IReadOnlyList<string> files, string extension)
    {
        (int Width, int Height)? expected = null;
        foreach (var path in files)
        {
            (int Width, int Height) size;
            if (extension.Equals(".png", StringComparison.OrdinalIgnoreCase))
            {
                using var bitmap = SKBitmap.Decode(path) ?? throw new InvalidDataException($"Не удалось прочитать PNG: {Path.GetFileName(path)}");
                size = (bitmap.Width, bitmap.Height);
            }
            else
            {
                using var svg = new SKSvg();
                var picture = svg.Load(path) ?? throw new InvalidDataException($"Не удалось прочитать SVG: {Path.GetFileName(path)}");
                size = ((int)Math.Round(picture.CullRect.Width), (int)Math.Round(picture.CullRect.Height));
            }
            if (size.Width <= 0 || size.Height <= 0) throw new InvalidDataException($"У кадра {Path.GetFileName(path)} неверный размер.");
            if (expected is { } known && known != size)
                throw new InvalidDataException($"Размер кадра {Path.GetFileName(path)} отличается от остальных. Сохрани одинаковый холст для всей последовательности.");
            expected = size;
        }
        return expected ?? throw new InvalidDataException("В последовательности нет кадров.");
    }

    private void OnClipSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSelection || ClipList.SelectedItem is not ClipEntry entry) return;
        try { if (entry.IsBuiltInWalk) LoadBuiltInWalk(entry); else LoadClip(entry); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            FooterStatus.Text = $"Клип не загрузился: {ex.Message}";
        }
    }

    private void LoadClip(ClipEntry entry)
    {
        _timer.Stop();
        _player.Stop();
        DisposePreviewFrames();
        _selectedClip = entry;
        _builtInWalkSelected = false;
        _walkManifestDocument = null;
        LayerList.ItemsSource = null;
        SetLayerEditorEnabled(false);
        _manifest = JsonSerializer.Deserialize<ClipManifest>(File.ReadAllText(entry.ManifestPath), JsonOptions)
            ?? throw new InvalidDataException("Пустой манифест клипа.");
        _manifestPath = entry.ManifestPath;
        var root = Path.GetDirectoryName(entry.ManifestPath)!;
        foreach (var frame in _manifest.Frames)
        {
            var fullPath = Path.GetFullPath(Path.Combine(root, frame.Source.Replace('/', Path.DirectorySeparatorChar)));
            if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Путь кадра выходит за папку клипа.");
            _previewFrames.Add(new FrameAsset(fullPath));
        }
        var frameDefinitions = _manifest.Frames.Select(frame => new AnimationFrame(frame.Source, frame.DurationMs)).ToArray();
        var clip = new FrameAnimationClip(_manifest.Id, _manifest.Name, _manifest.State, _manifest.FramesPerSecond,
            frameDefinitions, _manifest.Loop ? AnimationPlaybackMode.Loop : AnimationPlaybackMode.Once,
            _manifest.PlaybackSpeed, _manifest.Priority, _manifest.Interruptible,
            Markers: _manifest.Markers.Select(marker => new AnimationMarker(marker.Frame, marker.Name, marker.Payload)).ToArray());
        _player.Play(clip, _manifest.Priority, force: true);
        _player.Pause();
        NameBox.Text = _manifest.Name;
        StatePicker.SelectedItem = StatePicker.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Content?.ToString(), _manifest.State, StringComparison.OrdinalIgnoreCase))
            ?? StatePicker.Items.OfType<ComboBoxItem>().First();
        FpsBox.Text = _manifest.FramesPerSecond.ToString(System.Globalization.CultureInfo.InvariantCulture);
        LoopBox.IsChecked = _manifest.Loop;
        PopulateFrameTrack();
        Playhead.Minimum = 0;
        Playhead.Maximum = Math.Max(0, _previewFrames.Count - 1);
        Playhead.Value = 0;
        PlayButton.Content = "▶";
        UpdateReadout();
        FooterStatus.Text = $"{_manifest.Type} · {_manifest.Width}×{_manifest.Height} · {_previewFrames.Count} кадров";
        PreviewStatus.Text = _manifest.Name;
        Preview.InvalidateVisual();
    }

    private void LoadBuiltInWalk(ClipEntry entry)
    {
        _timer.Stop();
        _player.Stop();
        DisposePreviewFrames();
        _selectedClip = entry;
        _manifest = entry.Manifest;
        _manifestPath = entry.ManifestPath;
        _walkManifestDocument = JsonNode.Parse(File.ReadAllText(entry.ManifestPath)) as JsonObject
            ?? throw new InvalidDataException("Пустой манифест Walk.");
        _builtInWalkSelected = true;
        _builtInWalkPaused = false;
        _baseScene?.Dispose();
        if (CharacterPicker.SelectedItem is CharacterEntry character) _baseScene = CharacterScene.Load(character.Root);
        if (_baseScene is null) throw new InvalidDataException("Персонаж не загружен.");
        _baseScene.PlayBody("walk", hold: true);
        if (entry.WalkDirection != 0)
        {
            _baseScene.StartManualWalk(entry.WalkDirection);
            _baseScene.SetWalkPreviewFrameRate(entry.Manifest.FramesPerSecond);
        }
        _baseScene.SetWalkFrame(0);
        NameBox.Text = "Walk";
        StatePicker.SelectedItem = StatePicker.Items.OfType<ComboBoxItem>().First(item => item.Content?.ToString() == "Walk");
        FpsBox.Text = _baseScene.WalkFrameRate.ToString(System.Globalization.CultureInfo.InvariantCulture);
        LoopBox.IsChecked = entry.Manifest.Loop;
        RefreshWalkLayerList();
        PopulateFrameTrack(_baseScene.WalkFrameCount);
        _loadingSelection = true;
        Playhead.Minimum = 0;
        Playhead.Maximum = Math.Max(0, _baseScene.WalkFrameCount - 1);
        Playhead.Value = 0;
        _loadingSelection = false;
        PlayButton.Content = "Ⅱ";
        PreviewStatus.Text = "Walk · слои";
        FooterStatus.Text = "Встроенная ходьба: выбери слой, перетащи его в предпросмотр или измени порядок. Изменения сохраняются в проект.";
        _previousTick = _clock.Elapsed.TotalSeconds;
        _timer.Start();
        UpdateReadout();
        Preview.InvalidateVisual();
    }

    private void OnSaveClip(object sender, RoutedEventArgs e)
    {
        if (_manifest is null || _manifestPath is null || string.IsNullOrWhiteSpace(NameBox.Text)) return;
        if (!double.TryParse(FpsBox.Text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var fps) || fps <= 0 || fps > 120)
        {
            Rarity.Desktop.Services.ThemedDialog.Show(this, "FPS должен быть числом от 0 до 120.", "Проверь параметры", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_builtInWalkSelected)
        {
            SaveBuiltInWalk(fps);
            return;
        }
        _manifest.Name = NameBox.Text.Trim();
        _manifest.State = GetSelectedState();
        _manifest.FramesPerSecond = fps;
        _manifest.Loop = LoopBox.IsChecked == true;
        File.WriteAllText(_manifestPath, JsonSerializer.Serialize(_manifest, JsonOptions));
        if (CharacterPicker.SelectedItem is CharacterEntry character) LoadClipLibrary(character);
        var updated = ((IEnumerable<ClipEntry>)ClipList.ItemsSource!).First(entry => entry.ManifestPath == _manifestPath);
        ClipList.SelectedItem = updated;
        FooterStatus.Text = "Параметры клипа сохранены.";
        LoadClip(updated);
    }

    private void OnPlayPause(object sender, RoutedEventArgs e)
    {
        if (_builtInWalkSelected)
        {
            _builtInWalkPaused = !_builtInWalkPaused;
            _baseScene?.SetWalkPaused(_builtInWalkPaused);
            if (_builtInWalkPaused) _timer.Stop();
            else { _previousTick = _clock.Elapsed.TotalSeconds; _timer.Start(); }
            PlayButton.Content = _builtInWalkPaused ? "▶" : "Ⅱ";
            Preview.InvalidateVisual();
            return;
        }
        if (_manifest is null || _previewFrames.Count == 0) return;
        if (_player.IsPlaying)
        {
            _player.Pause();
            _timer.Stop();
            PlayButton.Content = "▶";
        }
        else
        {
            if (_player.Clip is null)
                _player.Play(CreateClip(), _manifest.Priority, force: true);
            _player.Resume();
            _previousTick = _clock.Elapsed.TotalSeconds;
            _timer.Start();
            PlayButton.Content = "Ⅱ";
        }
        Preview.InvalidateVisual();
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        if (_builtInWalkSelected)
        {
            _builtInWalkPaused = true;
            _baseScene?.SetWalkPaused(true);
            PlayButton.Content = "▶";
            SetPlayhead(0);
            return;
        }
        if (_manifest is not null && _previewFrames.Count > 0)
        {
            _player.Play(CreateClip(), _manifest.Priority, force: true);
            _player.Pause();
        }
        PlayButton.Content = "▶";
        SetPlayhead(0);
    }

    private void OnPreviousFrame(object sender, RoutedEventArgs e) => StepFrame(-1);
    private void OnNextFrame(object sender, RoutedEventArgs e) => StepFrame(1);
    private void StepFrame(int amount)
    {
        _timer.Stop();
        _player.Pause();
        if (_builtInWalkSelected) { _builtInWalkPaused = true; _baseScene?.SetWalkPaused(true); }
        PlayButton.Content = "▶";
        var currentFrame = _builtInWalkSelected && _baseScene is not null
            ? _baseScene.WalkFrame % Math.Max(1, _baseScene.WalkFrameCount) : _player.FrameIndex;
        SetPlayhead(Math.Clamp(currentFrame + amount, 0, Math.Max(0, _builtInWalkSelected ? _baseScene?.WalkFrameCount - 1 ?? 0 : _previewFrames.Count - 1)));
    }

    private void OnPlayheadChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingSelection || _manifest is null) return;
        if (_builtInWalkSelected) _baseScene?.SetWalkFrame((int)Math.Round(Playhead.Value));
        else if (_previewFrames.Count > 0) _player.SeekFrame((int)Math.Round(Playhead.Value));
        else return;
        UpdateFrameTrackSelection();
        UpdateReadout();
        Preview.InvalidateVisual();
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed.TotalSeconds;
        if (_builtInWalkSelected && _baseScene is not null)
        {
            var dt = Math.Clamp(now - _previousTick, 0, .25);
            _previousTick = now;
            _baseScene.Update(dt, null, null);
            var frameIndex = _baseScene.WalkFrame % Math.Max(1, _baseScene.WalkFrameCount);
            _loadingSelection = true;
            Playhead.Value = frameIndex;
            _loadingSelection = false;
            UpdateReadout();
            UpdateFrameTrackSelection();
            Preview.InvalidateVisual();
            return;
        }
        var update = _player.Advance(Math.Clamp(now - _previousTick, 0, .25));
        _previousTick = now;
        if (update.Completed)
        {
            _timer.Stop();
            PlayButton.Content = "▶";
        }
        SetPlayhead(update.FrameIndex);
        Preview.InvalidateVisual();
    }

    private void SetPlayhead(int frame)
    {
        if (_builtInWalkSelected) _baseScene?.SetWalkFrame(frame);
        else _player.SeekFrame(frame);
        _loadingSelection = true;
        Playhead.Value = frame;
        _loadingSelection = false;
        UpdateReadout();
        UpdateFrameTrackSelection();
        Preview.InvalidateVisual();
    }

    private string GetSelectedState() => (StatePicker.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Idle";

    private void SaveBuiltInWalk(double fps)
    {
        if (_walkManifestDocument is null || _baseScene is null || _manifestPath is null || _manifest is null || _selectedClip is null) return;
        try
        {
            if (_walkLayerSelection is not null)
            {
                if (!int.TryParse(LayerXBox.Text, out var layerX) || !int.TryParse(LayerYBox.Text, out var layerY))
                {
                    Rarity.Desktop.Services.ThemedDialog.Show(this, "Смещение слоя должно быть целым числом.", "Проверь координаты", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                _baseScene.SetWalkLayerOffset(_walkLayerSelection, layerX, layerY);
            }
            _walkManifestDocument["frame_rate"] = fps;
            _walkManifestDocument["loop"] = LoopBox.IsChecked == true;
            var manifestLayers = _walkManifestDocument["layers"]?.AsArray()
                ?? throw new InvalidDataException("В манифесте Walk нет слоёв.");
            foreach (var layer in _baseScene.GetWalkLayers())
            {
                var definition = manifestLayers.FirstOrDefault(node =>
                    string.Equals(node?["id"]?.GetValue<string>(), layer.Id, StringComparison.Ordinal));
                if (definition is null) continue;
                definition["z"] = layer.Z;
                definition["offset"] = new JsonArray(JsonValue.Create(layer.OffsetX), JsonValue.Create(layer.OffsetY));
            }
            File.WriteAllText(_manifestPath, _walkManifestDocument.ToJsonString(JsonOptions));
            if (CharacterPicker.SelectedItem is CharacterEntry character)
            {
                var characterManifest = Path.Combine(character.Root, "character.json");
                var characterDocument = JsonNode.Parse(File.ReadAllText(characterManifest))?.AsObject()
                    ?? throw new InvalidDataException("Не удалось прочитать character.json.");
                if (_selectedClip.WalkDirection == 0 && characterDocument["source_animations"] is JsonObject sources && sources["walk"] is JsonObject walkSource)
                    walkSource["frame_rate"] = fps;
                if (_selectedClip.WalkDirection == 0)
                    File.WriteAllText(characterManifest, characterDocument.ToJsonString(JsonOptions));
                _baseScene.Dispose();
                _baseScene = CharacterScene.Load(character.Root);
                _baseScene.PlayBody("walk", hold: true);
                if (_selectedClip.WalkDirection != 0)
                {
                    _baseScene.StartManualWalk(_selectedClip.WalkDirection);
                    _baseScene.SetWalkPreviewFrameRate(fps);
                }
                _baseScene.SetWalkFrame((int)Playhead.Value);
                if (_builtInWalkPaused) _baseScene.SetWalkPaused(true);
            }
            _manifest.FramesPerSecond = fps;
            _manifest.Loop = LoopBox.IsChecked == true;
            RefreshWalkLayerList();
            _previousTick = _clock.Elapsed.TotalSeconds;
            FooterStatus.Text = "Walk и порядок слоёв сохранены в файлах персонажа.";
            Preview.InvalidateVisual();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Rarity.Desktop.Services.ThemedDialog.Show(this, ex.Message, "Не удалось сохранить Walk", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RefreshWalkLayerList()
    {
        if (!_builtInWalkSelected || _baseScene is null) return;
        var layers = _baseScene.GetWalkLayers().OrderByDescending(layer => layer.Z).ToArray();
        LayerList.ItemsSource = layers;
        LayerList.SelectedItem = layers.FirstOrDefault(layer => layer.Id == _walkLayerSelection) ?? layers.FirstOrDefault();
        SetLayerEditorEnabled(layers.Length > 0);
    }

    private void SetLayerEditorEnabled(bool enabled)
    {
        LayerXBox.IsEnabled = enabled;
        LayerYBox.IsEnabled = enabled;
        SaveLayerButton.IsEnabled = enabled;
    }

    private void OnLayerSelected(object sender, SelectionChangedEventArgs e)
    {
        if (LayerList.SelectedItem is not WalkLayerSettings layer) return;
        _walkLayerSelection = layer.Id;
        LayerXBox.Text = layer.OffsetX.ToString(System.Globalization.CultureInfo.InvariantCulture);
        LayerYBox.Text = layer.OffsetY.ToString(System.Globalization.CultureInfo.InvariantCulture);
        PreviewStatus.Text = $"Walk · {layer.Id}";
        Preview.Focus();
        Preview.InvalidateVisual();
    }

    private void OnLayerDragStart(object sender, MouseButtonEventArgs e) => _layerDragStart = e.GetPosition(LayerList);

    private void OnLayerDragMove(object sender, MouseEventArgs e)
    {
        if (!_builtInWalkSelected || e.LeftButton != MouseButtonState.Pressed || LayerList.SelectedItem is not WalkLayerSettings layer)
            return;
        var point = e.GetPosition(LayerList);
        if (Math.Abs(point.X - _layerDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - _layerDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        LayerList.AllowDrop = true;
        DragDrop.DoDragDrop(LayerList, layer.Id, DragDropEffects.Move);
    }

    private void OnLayerDrop(object sender, DragEventArgs e)
    {
        if (!_builtInWalkSelected || _baseScene is null || e.Data.GetData(typeof(string)) is not string draggedId ||
            e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(LayerList, source) is not ListBoxItem targetItem ||
            targetItem.DataContext is not WalkLayerSettings target) return;
        var current = _baseScene.GetWalkLayers().OrderBy(layer => layer.Z).ToList();
        var from = current.FindIndex(layer => layer.Id == draggedId);
        var to = current.FindIndex(layer => layer.Id == target.Id);
        if (from < 0 || to < 0 || from == to) return;
        var item = current[from];
        current.RemoveAt(from);
        current.Insert(to, item);
        while (_baseScene.GetWalkLayers().OrderBy(layer => layer.Z).Select(layer => layer.Id)
                   .SequenceEqual(current.Select(layer => layer.Id)) is false)
        {
            var ordered = _baseScene.GetWalkLayers().OrderBy(layer => layer.Z).ToList();
            var index = ordered.FindIndex(layer => layer.Id == draggedId);
            var targetIndex = current.FindIndex(layer => layer.Id == draggedId);
            if (index == targetIndex) break;
            _baseScene.MoveWalkLayer(draggedId, Math.Sign(targetIndex - index));
        }
        _walkLayerSelection = draggedId;
        RefreshWalkLayerList();
        FooterStatus.Text = "Порядок слоёв изменён. Нажми «Сохранить слои», чтобы записать его в проект.";
        Preview.InvalidateVisual();
    }

    private void OnMoveLayerUp(object sender, RoutedEventArgs e) => MoveSelectedLayer(1);
    private void OnMoveLayerDown(object sender, RoutedEventArgs e) => MoveSelectedLayer(-1);

    private void MoveSelectedLayer(int direction)
    {
        if (!_builtInWalkSelected || _baseScene is null || _walkLayerSelection is null) return;
        if (_baseScene.MoveWalkLayer(_walkLayerSelection, direction))
        {
            RefreshWalkLayerList();
            FooterStatus.Text = "Порядок изменён в предпросмотре. Нажми «Сохранить слои», чтобы записать его в проект.";
            Preview.InvalidateVisual();
        }
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_builtInWalkSelected || _walkLayerSelection is null) return;
        _draggingWalkLayer = true;
        _lastPreviewPointer = e.GetPosition(Preview);
        Preview.CaptureMouse();
        e.Handled = true;
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingWalkLayer || _baseScene is null || _walkLayerSelection is null || e.LeftButton != MouseButtonState.Pressed) return;
        var point = e.GetPosition(Preview);
        var displayScale = Math.Min(Preview.ActualWidth / _baseScene.Width, Preview.ActualHeight / _baseScene.Height);
        var sourceScale = Math.Max(.001, displayScale * _baseScene.WalkStageScale);
        if (LayerList.SelectedItem is WalkLayerSettings selected)
        {
            var x = selected.OffsetX + (int)Math.Round((point.X - _lastPreviewPointer.X) / sourceScale);
            var y = selected.OffsetY + (int)Math.Round((point.Y - _lastPreviewPointer.Y) / sourceScale);
            _baseScene.SetWalkLayerOffset(selected.Id, x, y);
            LayerXBox.Text = x.ToString(System.Globalization.CultureInfo.InvariantCulture);
            LayerYBox.Text = y.ToString(System.Globalization.CultureInfo.InvariantCulture);
            LayerList.ItemsSource = _baseScene.GetWalkLayers().OrderByDescending(layer => layer.Z).ToArray();
            LayerList.SelectedItem = _baseScene.GetWalkLayers().First(layer => layer.Id == selected.Id);
        }
        _lastPreviewPointer = point;
        Preview.InvalidateVisual();
    }

    private void OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingWalkLayer) return;
        _draggingWalkLayer = false;
        Preview.ReleaseMouseCapture();
        FooterStatus.Text = "Положение слоя изменено в предпросмотре. Нажми «Сохранить слои», чтобы записать его в проект.";
    }

    private void PopulateFrameTrack(int? frameCount = null)
    {
        FrameTrack.Children.Clear();
        if (_manifest is null) return;
        var count = frameCount ?? _manifest.Frames.Count;
        for (var i = 0; i < count; i++)
        {
            var index = i;
            var button = new Button
            {
                Content = (i + 1).ToString("00"), Width = 36, Height = 26, Padding = new Thickness(2), FontSize = 11,
                Margin = new Thickness(0, 0, 3, 3), Tag = index, ToolTip = $"Кадр {i + 1}"
            };
            button.Click += (_, _) => SetPlayhead(index);
            FrameTrack.Children.Add(button);
        }
        UpdateFrameTrackSelection();
    }

    private void UpdateFrameTrackSelection()
    {
        for (var i = 0; i < FrameTrack.Children.Count; i++)
            if (FrameTrack.Children[i] is Button button)
                button.Style = (Style)FindResource(i == (_builtInWalkSelected && _baseScene is not null
                    ? _baseScene.WalkFrame % Math.Max(1, _baseScene.WalkFrameCount) : _player.FrameIndex)
                    ? "PrimaryButton" : "RarityDarkButton");
    }

    private void OnOpenTestWindow(object sender, RoutedEventArgs e)
    {
        if (CharacterPicker.SelectedItem is not CharacterEntry character) return;
        var window = new TestPreviewWindow(character.Root) { Owner = this };
        window.Show();
    }

    private void UpdateReadout()
    {
        if (_manifest is null) return;
        var frame = _builtInWalkSelected && _baseScene is not null
            ? _baseScene.WalkFrame % Math.Max(1, _baseScene.WalkFrameCount) : _player.FrameIndex;
        var count = _builtInWalkSelected && _baseScene is not null ? _baseScene.WalkFrameCount : _manifest.Frames.Count;
        FrameReadout.Text = $"Кадр {frame + 1} / {count}";
        TimeReadout.Text = $"{frame / Math.Max(1, _manifest.FramesPerSecond):0.00} сек · {_manifest.FramesPerSecond:0.##} FPS";
    }

    private FrameAnimationClip CreateClip() => new(_manifest!.Id, _manifest.Name, _manifest.State,
        _manifest.FramesPerSecond, _manifest.Frames.Select(frame => new AnimationFrame(frame.Source, frame.DurationMs)).ToArray(),
        _manifest.Loop ? AnimationPlaybackMode.Loop : AnimationPlaybackMode.Once, _manifest.PlaybackSpeed,
        _manifest.Priority, _manifest.Interruptible,
        Markers: _manifest.Markers.Select(marker => new AnimationMarker(marker.Frame, marker.Name, marker.Payload)).ToArray());

    private void OnPaintSurface(object? sender, SkiaSharp.Views.Desktop.SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(new SKColor(0x15, 0x15, 0x1A));
        const int tile = 20;
        using var checkerPaint = new SKPaint { Color = new SKColor(0x1B, 0x1B, 0x22) };
        for (var y = 0; y < e.Info.Height; y += tile)
        for (var x = 0; x < e.Info.Width; x += tile)
            if (((x / tile) + (y / tile)) % 2 == 0)
                canvas.DrawRect(new SKRect(x, y, Math.Min(x + tile, e.Info.Width), Math.Min(y + tile, e.Info.Height)),
                    checkerPaint);
        if (_previewFrames.Count > 0)
        {
            var frame = _previewFrames[Math.Clamp(_player.FrameIndex, 0, _previewFrames.Count - 1)];
            DrawFrame(canvas, frame, e.Info.Width, e.Info.Height);
        }
        else if (_baseScene is not null)
        {
            var scale = Math.Min(e.Info.Width / (float)_baseScene.Width, e.Info.Height / (float)_baseScene.Height);
            canvas.Save();
            canvas.Translate((e.Info.Width - _baseScene.Width * scale) / 2, (e.Info.Height - _baseScene.Height * scale) / 2);
            canvas.Scale(scale);
            _baseScene.Draw(canvas);
            canvas.Restore();
        }
    }

    private static void DrawFrame(SKCanvas canvas, FrameAsset asset, int width, int height)
    {
        var scale = Math.Min(width / (float)asset.Width, height / (float)asset.Height);
        var x = (width - asset.Width * scale) / 2;
        var y = (height - asset.Height * scale) / 2;
        if (asset.Bitmap is { } bitmap)
            canvas.DrawBitmap(bitmap, new SKRect(x, y, x + asset.Width * scale, y + asset.Height * scale), SKSamplingOptions.Default);
        else if (asset.Svg?.Picture is { } picture)
        {
            canvas.Save();
            canvas.Translate(x, y);
            canvas.Scale(scale);
            canvas.DrawPicture(picture);
            canvas.Restore();
        }
    }

    private void DisposePreviewFrames()
    {
        foreach (var frame in _previewFrames) frame.Dispose();
        _previewFrames.Clear();
    }

    private static string Slug(string value)
    {
        var cleaned = Regex.Replace(value.Trim().ToLowerInvariant(), @"[^a-z0-9а-яё]+", "-").Trim('-');
        return string.IsNullOrWhiteSpace(cleaned) ? "animation" : cleaned;
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var path = Path.Combine(_userRoot, "studio-window.json");
        Directory.CreateDirectory(_userRoot);
        var bounds = new WindowBounds(Left, Top, Width, Height);
        File.WriteAllText(path, JsonSerializer.Serialize(bounds, JsonOptions));
    }

    private void RestoreStudioBounds()
    {
        var path = Path.Combine(_userRoot, "studio-window.json");
        if (!File.Exists(path)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<WindowBounds>(File.ReadAllText(path), JsonOptions);
            if (saved is null || saved.Width < MinWidth || saved.Height < MinHeight) return;
            Width = Math.Min(saved.Width, SystemParameters.WorkArea.Width);
            Height = Math.Min(saved.Height, SystemParameters.WorkArea.Height);
            if (saved.Left >= SystemParameters.WorkArea.Left && saved.Top >= SystemParameters.WorkArea.Top &&
                saved.Left + Width <= SystemParameters.WorkArea.Right && saved.Top + Height <= SystemParameters.WorkArea.Bottom)
            { Left = saved.Left; Top = saved.Top; }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private sealed record CharacterEntry(string Id, string Name, string Root)
    {
        public override string ToString() => Name;
    }
    private sealed record ClipEntry(string Name, string State, string ManifestPath, ClipManifest Manifest, bool IsBuiltInWalk = false, int WalkDirection = 0)
    {
        public string DisplayName => $"{Name}\n{State}";
    }
    private sealed record WindowBounds(double Left, double Top, double Width, double Height);

    private sealed class ClipManifest
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string State { get; set; } = "Idle";
        public string Type { get; set; } = "WholeCharacter";
        public int Width { get; set; }
        public int Height { get; set; }
        public double FramesPerSecond { get; set; } = 24;
        public bool Loop { get; set; } = true;
        public double PlaybackSpeed { get; set; } = 1;
        public int Priority { get; set; }
        public bool Interruptible { get; set; } = true;
        public List<ClipFrame> Frames { get; set; } = [];
        public List<ClipMarker> Markers { get; set; } = [];
    }

    private sealed class ClipFrame
    {
        public ClipFrame() { }
        public ClipFrame(string source, double? durationMs = null) { Source = source; DurationMs = durationMs; }
        public string Source { get; set; } = string.Empty;
        public double? DurationMs { get; set; }
    }
    private sealed class ClipMarker
    {
        public ClipMarker() { }
        public ClipMarker(int frame, string name, string? payload = null) { Frame = frame; Name = name; Payload = payload; }
        public int Frame { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Payload { get; set; }
    }

    private sealed class FrameAsset : IDisposable
    {
        public FrameAsset(string path)
        {
            if (Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            {
                Bitmap = SKBitmap.Decode(path) ?? throw new InvalidDataException($"Не удалось загрузить кадр {Path.GetFileName(path)}.");
                Width = Bitmap.Width;
                Height = Bitmap.Height;
            }
            else
            {
                Svg = new SKSvg();
                var picture = Svg.Load(path) ?? throw new InvalidDataException($"Не удалось загрузить SVG {Path.GetFileName(path)}.");
                Width = (int)Math.Round(picture.CullRect.Width);
                Height = (int)Math.Round(picture.CullRect.Height);
            }
        }
        public SKBitmap? Bitmap { get; }
        public SKSvg? Svg { get; }
        public int Width { get; }
        public int Height { get; }
        public void Dispose() { Bitmap?.Dispose(); Svg?.Dispose(); }
    }
}
