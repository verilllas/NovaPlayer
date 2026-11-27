using System.Diagnostics;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace NovaPlayer;

public sealed partial class MainWindow : Window
{
    private static readonly double[] Speeds = { 0.25, 0.5, 0.75, 1, 1.25, 1.5, 1.75, 2, 3 };

    private readonly MediaPlayer _mp = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private List<MediaEntry> _list = new();
    private MediaPlaybackItem? _current;
    private int _index = -1;
    private double _speed = 1;
    private double _pendingResume;
    private int _saveCounter;
    private bool _updatingSeek, _suppressList, _dialogOpen, _overPanel;

    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromMilliseconds(2500) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(2000) };

    public MainWindow()
    {
        InitializeComponent();

        Title = "Nova Player";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TopBar);
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1180, 720));

        try
        {
            AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"));
            AppLogo.Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "app.png")));
        }
        catch { }
        ConfigureCaptionButtons();

        Player.SetMediaPlayer(_mp);
        _mp.Volume = _settings.Volume;
        VolumeSlider.Value = _settings.Volume * 100;
        _mp.IsLoopingEnabled = _settings.Loop;
        UpdateLoopIcon();
        UpdateVolIcon();

        // События плеера приходят из фонового потока — переносим в UI
        _mp.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(OnOpened);
        _mp.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() => _ = OnEndedAsync());
        _mp.MediaFailed += (_, e) => DispatcherQueue.TryEnqueue(() => OnFailed(e.ErrorMessage));
        _mp.PlaybackSession.PlaybackStateChanged += (_, _) => DispatcherQueue.TryEnqueue(UpdatePlayState);
        _mp.PlaybackSession.BufferingStarted += (_, _) => DispatcherQueue.TryEnqueue(() => SetBuffering(true));
        _mp.PlaybackSession.BufferingEnded += (_, _) => DispatcherQueue.TryEnqueue(() => SetBuffering(false));

        _tick.Tick += (_, _) => OnTick();
        _tick.Start();
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (IsPlaying && !_overPanel) { Chrome.Opacity = 0; Chrome.IsHitTestVisible = false; }
        };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastBar.IsOpen = false; };

        Root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, _) => ShowChrome()), true);
        ControlPanel.PointerEntered += (_, _) => _overPanel = true;
        ControlPanel.PointerExited += (_, _) => _overPanel = false;
        PlaylistPanel.PointerEntered += (_, _) => _overPanel = true;
        PlaylistPanel.PointerExited += (_, _) => _overPanel = false;

        Closed += (_, _) => { SavePosition(); _settings.Save(); };

        RegisterAccelerators();
    }

    private MediaPlaybackSession Session => _mp.PlaybackSession;
    private bool IsPlaying => Session.PlaybackState == MediaPlaybackState.Playing;
    private bool IsFullscreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
    private bool IsCompact => AppWindow.Presenter.Kind == AppWindowPresenterKind.CompactOverlay;
    private static string Key(string path) => path.ToLowerInvariant();

    private void ConfigureCaptionButtons()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var tb = AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = Colors.White;
        tb.ButtonHoverForegroundColor = Colors.White;
        tb.ButtonPressedForegroundColor = Colors.White;
        tb.ButtonInactiveForegroundColor = Colors.Gray;
        tb.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(40, 255, 255, 255);
        tb.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(25, 255, 255, 255);
    }

    // ───────────────────────── Запуск и открытие файлов ─────────────────────────

    public async Task StartAsync(string? arg)
    {
        if (!string.IsNullOrEmpty(arg)) await OpenPathAsync(arg);

        if (!_settings.AssociationAsked)
        {
            _settings.AssociationAsked = true;
            _settings.Save();
            await Task.Delay(900);
            var dlg = new ContentDialog
            {
                Title = "Сделать Nova Player основным для видео?",
                Content = "Файлы MP4, MKV, AVI, MOV, WEBM и другие будут открываться двойным кликом.",
                PrimaryButtonText = "Да, настроить",
                CloseButtonText = "Не сейчас",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await ShowDialogAsync(dlg) == ContentDialogResult.Primary)
                await RegisterAssociationsAsync();
        }
    }

    public async Task OpenPathAsync(string path)
    {
        try
        {
            List<string> files;
            int start = 0;

            if (Directory.Exists(path))
            {
                files = EnumerateVideos(path);
            }
            else if (File.Exists(path))
            {
                files = EnumerateVideos(Path.GetDirectoryName(path)!);
                start = files.FindIndex(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase));
                if (start < 0) { files.Insert(0, path); start = 0; }
            }
            else return;

            if (files.Count == 0) { Toast("В папке нет видеофайлов"); return; }

            _list = files.Select(f => new MediaEntry(f)).ToList();
            _suppressList = true;
            Playlist.ItemsSource = _list;
            _suppressList = false;
            PlaylistTitle.Text = $"Список ({_list.Count})";

            await PlayAsync(start);
        }
        catch (Exception ex) { Toast($"Не удалось открыть: {ex.Message}"); }
    }

    private static List<string> EnumerateVideos(string dir) =>
        Directory.EnumerateFiles(dir)
            .Where(f => FileAssociation.Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .OrderBy(f => Path.GetFileName(f), new NaturalComparer())
            .ToList();

    private async Task PickFileAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
        foreach (var ext in FileAssociation.Extensions) picker.FileTypeFilter.Add(ext);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file is not null) await OpenPathAsync(file.Path);
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Воспроизвести";
        }
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (items.FirstOrDefault() is { } first) await OpenPathAsync(first.Path);
        }
        finally { deferral.Complete(); }
    }

    // ───────────────────────── Воспроизведение ─────────────────────────

    private async Task PlayAsync(int index)
    {
        if (index < 0 || index >= _list.Count) return;

        SavePosition();
        _index = index;
        var entry = _list[index];
        TitleText.Text = entry.Name;
        Title = $"{entry.Name} — Nova Player";
        SyncPlaylist();

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(entry.FullPath);
            var source = MediaSource.CreateFromStorageFile(file);
            bool hasExternalSubs = await AttachSubtitlesAsync(source, entry.FullPath);

            var item = new MediaPlaybackItem(source);
            item.TimedMetadataTracksChanged += (s, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (hasExternalSubs && s.TimedMetadataTracks.Count > 0)
                    s.TimedMetadataTracks.SetPresentationMode(0, TimedMetadataTrackPresentationMode.PlatformPresented);
            });

            _settings.Positions.TryGetValue(Key(entry.FullPath), out var saved);
            _pendingResume = saved > 5 ? saved : 0;

            _current = item;
            _mp.Source = item;
            _mp.Play();

            Player.Visibility = Visibility.Visible;
            EmptyState.Visibility = Visibility.Collapsed;
            SetBuffering(true);
        }
        catch (Exception ex) { Toast($"Не удалось воспроизвести: {ex.Message}"); }
    }

    // Субтитры .srt с тем же именем, что и у видео, подключаются автоматически
    private static async Task<bool> AttachSubtitlesAsync(MediaSource source, string videoPath)
    {
        try
        {
            var srt = Path.ChangeExtension(videoPath, ".srt");
            if (!File.Exists(srt)) return false;
            var sf = await StorageFile.GetFileFromPathAsync(srt);
            var stream = await sf.OpenReadAsync();
            source.ExternalTimedTextSources.Add(TimedTextSource.CreateFromStream(stream));
            return true;
        }
        catch { return false; }
    }

    private void OnOpened()
    {
        var dur = Session.NaturalDuration;
        SeekSlider.Maximum = Math.Max(1, dur.TotalSeconds);
        DurationText.Text = FormatTime(dur);

        if (_pendingResume > 0 && _pendingResume < dur.TotalSeconds - 10)
        {
            Session.Position = TimeSpan.FromSeconds(_pendingResume);
            Toast($"Продолжаем с {FormatTime(TimeSpan.FromSeconds(_pendingResume))}");
        }
        _pendingResume = 0;

        try { Session.PlaybackRate = _speed; } catch { }
        SetBuffering(false);
        UpdatePlayState();
    }

    private async Task OnEndedAsync()
    {
        ForgetPosition();
        if (_index + 1 < _list.Count) await PlayAsync(_index + 1);
        else { UpdatePlayState(); ShowChrome(); }
    }

    private void OnFailed(string message)
    {
        SetBuffering(false);
        Toast($"Не удалось воспроизвести файл. Возможно, не хватает кодека. {message}");
    }

    private void OnTick()
    {
        if (_mp.Source is null) return;
        var pos = Session.Position;

        _updatingSeek = true;
        try { SeekSlider.Value = Math.Min(pos.TotalSeconds, SeekSlider.Maximum); }
        finally { _updatingSeek = false; }
        TimeText.Text = FormatTime(pos);

        if (++_saveCounter >= 20) { _saveCounter = 0; SavePosition(); }   // раз в ~5 секунд
    }

    private void UpdatePlayState()
    {
        PlayIcon.Glyph = IsPlaying ? "\uE769" : "\uE768";
        ShowChrome();
    }

    private void SetBuffering(bool on)
    {
        Ring.IsActive = on;
        Ring.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SavePosition()
    {
        if (_index < 0 || _index >= _list.Count || _mp.Source is null) return;
        try
        {
            var key = Key(_list[_index].FullPath);
            double pos = Session.Position.TotalSeconds;
            double dur = Session.NaturalDuration.TotalSeconds;
            if (pos > 5 && dur > 0 && pos < dur - 10) _settings.Positions[key] = pos;
            else _settings.Positions.Remove(key);

            if (_settings.Positions.Count > 300)
                foreach (var k in _settings.Positions.Keys.Take(50).ToList()) _settings.Positions.Remove(k);
            _settings.Save();
        }
        catch { }
    }

    private void ForgetPosition()
    {
        if (_index >= 0 && _index < _list.Count) _settings.Positions.Remove(Key(_list[_index].FullPath));
    }

    private static string FormatTime(TimeSpan t) => t.TotalHours >= 1
        ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
        : $"{t.Minutes}:{t.Seconds:00}";

    // ───────────────────────── Управление ─────────────────────────

    private void TogglePlay()
    {
        if (_mp.Source is null) { _ = PickFileAsync(); return; }
        if (IsPlaying) _mp.Pause(); else _mp.Play();
    }

    private void Seek(double seconds)
    {
        if (_mp.Source is null) return;
        var dur = Session.NaturalDuration;
        var target = Session.Position + TimeSpan.FromSeconds(seconds);
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        if (dur > TimeSpan.Zero && target > dur) target = dur;
        Session.Position = target;
    }

    private void SeekPercent(int percent)
    {
        if (_mp.Source is null) return;
        Session.Position = TimeSpan.FromSeconds(Session.NaturalDuration.TotalSeconds * percent / 100.0);
    }

    private async Task NextAsync()
    {
        if (_index + 1 < _list.Count) await PlayAsync(_index + 1);
        else Toast("Это последний файл");
    }

    private async Task PrevAsync()
    {
        if (_mp.Source is not null && Session.Position.TotalSeconds > 3) Session.Position = TimeSpan.Zero;
        else if (_index > 0) await PlayAsync(_index - 1);
    }

    private void ChangeVolume(double delta)
    {
        double v = Math.Clamp(_mp.Volume + delta, 0, 1);
        _mp.IsMuted = false;
        VolumeSlider.Value = v * 100;      // обработчик слайдера применит громкость
        Toast($"Громкость {v * 100:0}%");
    }

    private void ToggleMute()
    {
        _mp.IsMuted = !_mp.IsMuted;
        UpdateVolIcon();
        Toast(_mp.IsMuted ? "Звук выключен" : "Звук включён");
    }

    private void UpdateVolIcon()
    {
        if (VolIcon is null) return;
        VolIcon.Glyph = (_mp.IsMuted || _mp.Volume <= 0.001) ? "\uE74F" : "\uE767";
    }

    private void SetSpeed(double speed)
    {
        _speed = speed;
        try { Session.PlaybackRate = speed; } catch { }
        SpeedText.Text = speed.ToString("0.##", CultureInfo.InvariantCulture) + "×";
        Toast($"Скорость {SpeedText.Text}");
    }

    private void StepSpeed(int dir)
    {
        int i = Array.FindIndex(Speeds, s => Math.Abs(s - _speed) < 0.001);
        if (i < 0) i = 3;
        SetSpeed(Speeds[Math.Clamp(i + dir, 0, Speeds.Length - 1)]);
    }

    private void ToggleLoop()
    {
        _settings.Loop = !_settings.Loop;
        _mp.IsLoopingEnabled = _settings.Loop;
        UpdateLoopIcon();
        Toast(_settings.Loop ? "Повтор включён" : "Повтор выключен");
    }

    private void UpdateLoopIcon() => LoopIcon.Opacity = _settings.Loop ? 1.0 : 0.45;

    // ───────────────────────── Режимы окна ─────────────────────────

    private void ToggleFullscreen()
    {
        AppWindow.SetPresenter(IsFullscreen ? AppWindowPresenterKind.Default : AppWindowPresenterKind.FullScreen);
        UpdateModeUi();
    }

    private void TogglePip()
    {
        AppWindow.SetPresenter(IsCompact ? AppWindowPresenterKind.Default : AppWindowPresenterKind.CompactOverlay);
        UpdateModeUi();
    }

    private void UpdateModeUi()
    {
        FullscreenIcon.Glyph = IsFullscreen ? "\uE73F" : "\uE740";
        ControlPanel.Visibility = IsCompact ? Visibility.Collapsed : Visibility.Visible;
        if (IsCompact) PlaylistPanel.Visibility = Visibility.Collapsed;
        ShowChrome();
    }

    private void ShowChrome()
    {
        Chrome.Opacity = 1;
        Chrome.IsHitTestVisible = true;
        _hideTimer.Stop();
        if (_mp.Source is not null && IsPlaying) _hideTimer.Start();
    }

    // ───────────────────────── Плейлист ─────────────────────────

    private void SyncPlaylist()
    {
        _suppressList = true;
        Playlist.SelectedIndex = _index;
        if (_index >= 0 && _index < _list.Count) Playlist.ScrollIntoView(_list[_index]);
        _suppressList = false;
    }

    private void Playlist_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressList) return;
        int i = Playlist.SelectedIndex;
        if (i >= 0 && i != _index) _ = PlayAsync(i);
    }

    private void Playlist_Click(object sender, RoutedEventArgs e)
    {
        PlaylistPanel.Visibility = PlaylistPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (PlaylistPanel.Visibility == Visibility.Visible) SyncPlaylist();
    }

    // ───────────────────────── Дорожки и субтитры ─────────────────────────

    private void Tracks_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) { Toast("Сначала откройте видео"); return; }

        var menu = new MenuFlyout();

        // Субтитры
        var subs = new MenuFlyoutSubItem { Text = "Субтитры" };
        var tracks = _current.TimedMetadataTracks;
        var subIdx = new List<uint>();
        for (uint i = 0; i < tracks.Count; i++)
        {
            var kind = tracks[(int)i].TimedMetadataKind;
            if (kind == TimedMetadataKind.Subtitle || kind == TimedMetadataKind.Caption) subIdx.Add(i);
        }

        var item = _current;
        var off = new RadioMenuFlyoutItem { Text = "Выключены", GroupName = "subs", IsChecked = true };
        off.Click += (_, _) => { foreach (var i in subIdx) item.TimedMetadataTracks.SetPresentationMode(i, TimedMetadataTrackPresentationMode.Disabled); };
        subs.Items.Add(off);

        foreach (var idx in subIdx)
        {
            var t = tracks[(int)idx];
            var mi = new RadioMenuFlyoutItem
            {
                Text = TrackName(t.Label, t.Language, (int)idx),
                GroupName = "subs",
                IsChecked = tracks.GetPresentationMode(idx) == TimedMetadataTrackPresentationMode.PlatformPresented
            };
            if (mi.IsChecked) off.IsChecked = false;
            var captured = idx;
            mi.Click += (_, _) =>
            {
                foreach (var i in subIdx)
                    item.TimedMetadataTracks.SetPresentationMode(i,
                        i == captured ? TimedMetadataTrackPresentationMode.PlatformPresented : TimedMetadataTrackPresentationMode.Disabled);
            };
            subs.Items.Add(mi);
        }
        if (subIdx.Count == 0)
            subs.Items.Add(new MenuFlyoutItem { Text = "Нет субтитров (положите .srt рядом с видео)", IsEnabled = false });
        menu.Items.Add(subs);

        // Звуковые дорожки
        var audio = new MenuFlyoutSubItem { Text = "Звуковая дорожка" };
        var atracks = _current.AudioTracks;
        for (int i = 0; i < atracks.Count; i++)
        {
            var t = atracks[i];
            var mi = new RadioMenuFlyoutItem
            {
                Text = TrackName(t.Label, t.Language, i),
                GroupName = "audio",
                IsChecked = atracks.SelectedIndex == i
            };
            int captured = i;
            mi.Click += (_, _) => item.AudioTracks.SelectedIndex = captured;
            audio.Items.Add(mi);
        }
        if (atracks.Count == 0)
            audio.Items.Add(new MenuFlyoutItem { Text = "Нет дорожек", IsEnabled = false });
        menu.Items.Add(audio);

        menu.ShowAt((FrameworkElement)sender);
    }

    private static string TrackName(string? label, string? lang, int i) =>
        !string.IsNullOrWhiteSpace(label) ? label
        : !string.IsNullOrWhiteSpace(lang) ? lang
        : $"Дорожка {i + 1}";

    // ───────────────────────── Ассоциации файлов ─────────────────────────

    private async Task RegisterAssociationsAsync()
    {
        try
        {
            FileAssociation.Register(Environment.ProcessPath!);
            Toast("Готово! Выберите Nova Player в открывшемся окне Windows");
            await Launcher.LaunchUriAsync(new Uri("ms-settings:defaultapps?registeredAppUser=Nova%20Player"));
        }
        catch (Exception ex) { Toast($"Не удалось настроить: {ex.Message}"); }
    }

    private async void Associate_Click(object sender, RoutedEventArgs e) => await RegisterAssociationsAsync();

    // ───────────────────────── Обработчики кнопок ─────────────────────────

    private async void OpenFile_Click(object sender, RoutedEventArgs e) => await PickFileAsync();

    private void Explorer_Click(object sender, RoutedEventArgs e)
    {
        if (_index < 0 || _index >= _list.Count) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_list[_index].FullPath}\"") { UseShellExecute = true });
    }

    private void ClickLayer_Tapped(object sender, TappedRoutedEventArgs e) => TogglePlay();

    private void ClickLayer_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_mp.Source is not null) ToggleFullscreen();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlay();
    private void Back10_Click(object sender, RoutedEventArgs e) => Seek(-10);
    private void Fwd10_Click(object sender, RoutedEventArgs e) => Seek(10);
    private async void Next_Click(object sender, RoutedEventArgs e) => await NextAsync();
    private async void Prev_Click(object sender, RoutedEventArgs e) => await PrevAsync();
    private void Mute_Click(object sender, RoutedEventArgs e) => ToggleMute();
    private void Loop_Click(object sender, RoutedEventArgs e) => ToggleLoop();
    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();
    private void Pip_Click(object sender, RoutedEventArgs e) => TogglePip();

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.IsAlwaysOnTop = !op.IsAlwaysOnTop;
            PinIcon.Glyph = op.IsAlwaysOnTop ? "\uE842" : "\uE718";
            Toast(op.IsAlwaysOnTop ? "Окно закреплено поверх остальных" : "Закрепление снято");
        }
    }

    private void Speed_Click(object sender, RoutedEventArgs e)
        => SetSpeed(double.Parse((string)((FrameworkElement)sender).Tag, CultureInfo.InvariantCulture));

    private void SeekSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSeek || _mp.Source is null) return;
        Session.Position = TimeSpan.FromSeconds(e.NewValue);
    }

    private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (VolIcon is null) return;
        _mp.Volume = e.NewValue / 100.0;
        _settings.Volume = _mp.Volume;
        if (e.NewValue > 0) _mp.IsMuted = false;
        UpdateVolIcon();
    }

    private void Root_Wheel(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(PlaylistPanel).Position;
        if (PlaylistPanel.Visibility == Visibility.Visible &&
            p.X >= 0 && p.Y >= 0 && p.X <= PlaylistPanel.ActualWidth && p.Y <= PlaylistPanel.ActualHeight)
            return;   // над списком колесо прокручивает список

        ChangeVolume(e.GetCurrentPoint(Root).Properties.MouseWheelDelta > 0 ? 0.05 : -0.05);
        e.Handled = true;
    }

    // ───────────────────────── Горячие клавиши ─────────────────────────

    private void RegisterAccelerators()
    {
        void Acc(VirtualKey key, VirtualKeyModifiers mod = VirtualKeyModifiers.None)
        {
            var a = new KeyboardAccelerator { Key = key, Modifiers = mod };
            a.Invoked += Accel_Invoked;
            Root.KeyboardAccelerators.Add(a);
        }

        foreach (var k in new[]
        {
            VirtualKey.Space, VirtualKey.K, VirtualKey.Left, VirtualKey.Right, VirtualKey.J, VirtualKey.L,
            VirtualKey.Up, VirtualKey.Down, VirtualKey.M, VirtualKey.F, VirtualKey.F11, VirtualKey.Escape,
            VirtualKey.PageDown, VirtualKey.N, VirtualKey.PageUp, VirtualKey.P, VirtualKey.Home,
            (VirtualKey)219, (VirtualKey)221, (VirtualKey)188, (VirtualKey)190,
            VirtualKey.Number0, VirtualKey.Number1, VirtualKey.Number2, VirtualKey.Number3, VirtualKey.Number4,
            VirtualKey.Number5, VirtualKey.Number6, VirtualKey.Number7, VirtualKey.Number8, VirtualKey.Number9
        })
            Acc(k);

        Acc(VirtualKey.Left, VirtualKeyModifiers.Shift);
        Acc(VirtualKey.Right, VirtualKeyModifiers.Shift);
        Acc(VirtualKey.O, VirtualKeyModifiers.Control);
    }

    private void Accel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_dialogOpen) return;
        var key = sender.Key;
        var mod = sender.Modifiers;

        // Когда фокус в списке файлов, стрелки вверх/вниз должны листать список
        if ((key == VirtualKey.Up || key == VirtualKey.Down) &&
            FocusManager.GetFocusedElement(Root.XamlRoot) is ListViewItem)
            return;

        bool handled = true;

        if (mod == VirtualKeyModifiers.Control && key == VirtualKey.O) _ = PickFileAsync();
        else if (key >= VirtualKey.Number0 && key <= VirtualKey.Number9) SeekPercent((key - VirtualKey.Number0) * 10);
        else
        {
            switch (key)
            {
                case VirtualKey.Space: case VirtualKey.K: TogglePlay(); break;
                case VirtualKey.Left: Seek(mod == VirtualKeyModifiers.Shift ? -30 : -5); break;
                case VirtualKey.Right: Seek(mod == VirtualKeyModifiers.Shift ? 30 : 5); break;
                case VirtualKey.J: Seek(-10); break;
                case VirtualKey.L: Seek(10); break;
                case VirtualKey.Up: ChangeVolume(0.05); break;
                case VirtualKey.Down: ChangeVolume(-0.05); break;
                case VirtualKey.M: ToggleMute(); break;
                case VirtualKey.F: case VirtualKey.F11: ToggleFullscreen(); break;
                case VirtualKey.Escape:
                    if (IsFullscreen) ToggleFullscreen();
                    else if (IsCompact) TogglePip();
                    else if (PlaylistPanel.Visibility == Visibility.Visible) PlaylistPanel.Visibility = Visibility.Collapsed;
                    else handled = false;
                    break;
                case VirtualKey.PageDown: case VirtualKey.N: _ = NextAsync(); break;
                case VirtualKey.PageUp: case VirtualKey.P: _ = PrevAsync(); break;
                case VirtualKey.Home: if (_mp.Source is not null) Session.Position = TimeSpan.Zero; break;
                case (VirtualKey)219: StepSpeed(-1); break;                  // [
                case (VirtualKey)221: StepSpeed(+1); break;                  // ]
                case (VirtualKey)188: if (!IsPlaying) _mp.StepBackwardOneFrame(); break;   // ,
                case (VirtualKey)190: if (!IsPlaying) _mp.StepForwardOneFrame(); break;    // .
                default: handled = false; break;
            }
        }
        args.Handled = handled;
    }

    // ───────────────────────── Служебное ─────────────────────────

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dlg)
    {
        dlg.XamlRoot = Root.XamlRoot;
        dlg.RequestedTheme = ElementTheme.Dark;
        _dialogOpen = true;
        try { return await dlg.ShowAsync(); }
        finally { _dialogOpen = false; }
    }

    private void Toast(string message)
    {
        ToastBar.Message = message;
        ToastBar.IsOpen = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }
}
