using ImageMagick;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
namespace AL_DL;
// Classe leggera per ogni riga della playlist
public class PlaylistVideoItem
{
    public int Index { get; set; }
    public string Url { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ChannelName { get; set; } = string.Empty; // Nome del canale / autore
    public string ViewCountText { get; set; } = string.Empty; // Es. "1,2 Mln visualizzazioni"
    public string Duration { get; set; } = "00:00";
    public string ThumbnailUrl { get; set; } = string.Empty;
    public System.Windows.Media.ImageSource? Favicon { get; set; }
    public DateTime DownloadedAt { get; set; } = DateTime.Now;

    public string DisplayTitle => $"{Index:D2} - {Title}";

    // Comoda per lo XAML: mostra "NomeCanale • 1.2M visualizzazioni" (gestendo eventuali campi vuoti)
    public string SubtitleInfo => string.Join(" • ",
        new[] { ChannelName, ViewCountText }.Where(s => !string.IsNullOrWhiteSpace(s)));
}



public partial class MainWindow : Window
{
    private readonly string _lastUrlFilePath = Path.Combine(AppContext.BaseDirectory, "last_url.txt");

    private static readonly HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
        DefaultRequestHeaders =
        {
            { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)" }
        }
    };
    private readonly ObservableCollection<VideoFormatCard> _videoCards = new();
    private readonly ObservableCollection<AudioFormatCard> _audioCards = new();
    private readonly ObservableCollection<SubtitleLangItem> _subtitleItems = new();
    private string _selectedAudioLangCode = "it";
    private JsonElement? _lastParsedVideoRoot;
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _downloadCts;
    private string _lastAutoPastedUrl = string.Empty;
    private byte[]? _currentOriginalThumbBytes;
    private string? _sniffedStreamUrl;
    private string? _sniffedReferer;
    private string? _sniffedUserAgent;
    private static readonly string _defaultDownloadFolder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "AL_DL");

    private static readonly string _folderConfigPath =
        Path.Combine(AppContext.BaseDirectory, "download_folder.txt");

    private string _customDownloadFolder = _defaultDownloadFolder;

    private string DownloadFolderPath =>
        string.IsNullOrWhiteSpace(_customDownloadFolder) ? _defaultDownloadFolder : _customDownloadFolder;



    public MainWindow()
    {
        InitializeComponent();
        LoadSavedDownloadFolder();
        LoadWindowsVersionInfo();
        RefreshDownloadActivityHeatmap();
        LstHistory.ItemsSource = _historyItems;
        LoadHistoryFromDisk();
        LstPlaylist.ItemsSource = _playlistItems;
        LoadDefaultThumbnail();
        LstVideoCards.ItemsSource = _videoCards;
        LstAudioCards.ItemsSource = _audioCards;
        LstSubtitles.ItemsSource = _subtitleItems;
    }
    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(_lastUrlFilePath))
            {
                string savedUrl = (await File.ReadAllTextAsync(_lastUrlFilePath)).Trim();
                if (!string.IsNullOrWhiteSpace(savedUrl))
                {
                    _lastAutoPastedUrl = savedUrl; // Evita conflitti con l'incolla automatico dagli appunti
                    TxtUrl.Text = savedUrl;
                }
            }
        }
        catch { }
    }
    private void PopulateMediaCardsFromJson(JsonElement root)
    {
        try
        {
            _lastParsedVideoRoot = root.Clone();
            _videoCards.Clear();
            _audioCards.Clear();
            _subtitleItems.Clear();

            // 1. ESTRAE LE RISOLUZIONI VIDEO REALI (ORIZZONTALI E VERTICALI: 8K, 4K, 2K, 1080P...)
            // 1. Aggiungi 'bool IsHdr' alla lista videoFormats:
            var videoFormats = new List<(int ShortSide, int RealHeight, long Size, double Fps, string Codec, string Ext, bool IsHdr)>();

            var audioLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (root.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in formats.EnumerateArray())
                {
                    string vcodec = f.TryGetProperty("vcodec", out var vc) ? (vc.GetString() ?? "none") : "none";
                    string acodec = f.TryGetProperty("acodec", out var ac) ? (ac.GetString() ?? "none") : "none";
                    long size = f.TryGetProperty("filesize", out var fs) && fs.ValueKind == JsonValueKind.Number ? fs.GetInt64()
                              : f.TryGetProperty("filesize_approx", out var fsa) && fsa.ValueKind == JsonValueKind.Number ? fsa.GetInt64() : 0;

                    if (vcodec != "none" &&
                        f.TryGetProperty("height", out var hProp) && hProp.ValueKind == JsonValueKind.Number)
                    {
                        int h = hProp.GetInt32();
                        int w = f.TryGetProperty("width", out var wProp) && wProp.ValueKind == JsonValueKind.Number
                            ? wProp.GetInt32()
                            : h;

                        // Usa il lato corto per classificare correttamente sia 16:9 che 9:16 (Shorts/Reels)
                        int shortSide = Math.Min(w, h);

                        double fps = f.TryGetProperty("fps", out var fpsP) && fpsP.ValueKind == JsonValueKind.Number ? fpsP.GetDouble() : 30;
                        string ext = f.TryGetProperty("ext", out var extP) ? (extP.GetString() ?? "mp4") : "mp4";

                        // Rende leggibile il codec (es. av01 -> AV1, vp09/vp9 -> VP9, avc1 -> H.264, hev1/hvc1 -> HEVC)
                        string rawCodec = (vcodec.Split('.').FirstOrDefault() ?? vcodec).ToLowerInvariant();
                        string cleanCodec = rawCodec switch
                        {
                            "av01" => "AV1",
                            "vp9" or "vp09" => "VP9",
                            "avc1" => "H.264",
                            "hev1" or "hvc1" => "HEVC",
                            _ => rawCodec.ToUpperInvariant()
                        };

                        string dynRange = f.TryGetProperty("dynamic_range", out var drProp) && drProp.ValueKind == JsonValueKind.String
    ? (drProp.GetString() ?? "SDR")
    : "SDR";
                        bool isHdr = !string.IsNullOrEmpty(dynRange) && !dynRange.Equals("SDR", StringComparison.OrdinalIgnoreCase);

                        videoFormats.Add((shortSide, h, size, fps, cleanCodec, ext, isHdr));
                    }

                    if (acodec != "none" && f.TryGetProperty("language", out var lp) && lp.ValueKind == JsonValueKind.String)
                    {
                        string? code = lp.GetString();
                        if (!string.IsNullOrWhiteSpace(code) && code != "none")
                            audioLangs.Add((code.Split('-').FirstOrDefault() ?? code).ToLowerInvariant());
                    }
                }
            }

            var groupedRes = videoFormats
                .Where(v => v.ShortSide >= 144)
                .GroupBy(v => v.ShortSide >= 4320 ? 4320
                            : v.ShortSide >= 2160 ? 2160
                            : v.ShortSide >= 1440 ? 1440
                            : v.ShortSide >= 1080 ? 1080
                            : v.ShortSide >= 720 ? 720
                            : v.ShortSide >= 480 ? 480
                            : v.ShortSide >= 360 ? 360
                            : v.ShortSide)
                .OrderByDescending(g => g.Key)
                .ToList();

            int targetHeight = 1080;
            if (CmbPrefQuality?.SelectedItem is ComboBoxItem qItem &&
                int.TryParse(qItem.Tag?.ToString(), out int parsedH))
            {
                targetHeight = parsedH;
            }


            // Ordina dando priorità ai codec moderni (AV1 / VP9) o dimensione maggiore
            for (int i = 0; i < groupedRes.Count; i++)
            {
                var best = groupedRes[i]
                    .OrderByDescending(x => x.IsHdr ? 1 : 0)
                    .ThenByDescending(x => x.Codec == "AV1" ? 2 : x.Codec == "VP9" ? 1 : 0)
                    .ThenByDescending(x => x.Size)
                    .First();

                string resLabel = groupedRes[i].Key switch
                {
                    4320 => "8K",
                    2160 => "4K",
                    1440 => "2K",
                    _ => $"{groupedRes[i].Key}P"
                };

                bool isPreferred = groupedRes[i].Key == targetHeight ||
                                   (i == 0 && !groupedRes.Any(g => g.Key == targetHeight));

                _videoCards.Add(new VideoFormatCard
                {
                    ResolutionLabel = resLabel,
                    SizeText = FormatBytes(best.Size),
                    FpsText = $"{Math.Round(best.Fps)} fps",
                    CodecText = best.Codec,
                    FormatFilter = $"bestvideo[height<={best.RealHeight}]",
                    IsBest = i == 0,
                    IsHdr = best.IsHdr,
                    IsSelected = isPreferred
                });
            }



            TabVideoHeader.Text = $"🎬 Video ({_videoCards.Count})";

            // 2. POPOLA LE PILLOLE DELLE LINGUE AUDIO
            PanelAudioLangPills.Children.Clear();
            if (audioLangs.Count == 0) audioLangs.Add("it");

            _selectedAudioLangCode = audioLangs.Contains("it") ? "it" : audioLangs.First();

            foreach (var lang in audioLangs.OrderBy(l => l == "it" ? 0 : 1).ThenBy(l => l))
            {
                string display;
                try
                {
                    var ci = System.Globalization.CultureInfo.GetCultureInfo(lang);
                    display = ci.NativeName.Length > 0
                        ? ci.NativeName.Substring(0, 1).ToUpper() + ci.NativeName.Substring(1)
                        : lang.ToUpperInvariant();
                }
                catch { display = lang.ToUpperInvariant(); }

                var rb = new RadioButton
                {
                    Content = $"{lang.ToUpperInvariant()}  {display}",
                    Tag = lang,
                    GroupName = "AudioLangPills",
                    IsChecked = lang == _selectedAudioLangCode,
                    Style = TryFindResource("LangPillStyle") as Style,
                    Margin = new Thickness(0, 0, 6, 6)
                };
                rb.Checked += (s, _) =>
                {
                    if (s is RadioButton r && r.Tag is string code)
                    {
                        _selectedAudioLangCode = code;
                        RefreshAudioBitrateCardsForLanguage(code);
                    }
                };
                PanelAudioLangPills.Children.Add(rb);
            }

            RefreshAudioBitrateCardsForLanguage(_selectedAudioLangCode);

            // 3. POPOLA SOLO I SOTTOTITOLI REALI/ORIGINALI (esclude le 200+ traduzioni auto)
            var subDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (root.TryGetProperty("subtitles", out var subsObj) && subsObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in subsObj.EnumerateObject())
                {
                    if (prop.Name == "live_chat" || subDict.ContainsKey(prop.Name)) continue;

                    string name = prop.Name;
                    if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0)
                    {
                        var first = prop.Value.EnumerateArray().FirstOrDefault();
                        if (first.ValueKind == JsonValueKind.Object &&
                            first.TryGetProperty("name", out var nProp) &&
                            nProp.GetString() is string nStr)
                        {
                            name = nStr;
                        }
                    }
                    subDict[prop.Name] = name;
                }
            }

            // Se non ci sono sottotitoli manuali, mostra solo l'eventuale trascrizione automatica nella lingua originale
            if (subDict.Count == 0 &&
                root.TryGetProperty("automatic_captions", out var autoObj) &&
                autoObj.ValueKind == JsonValueKind.Object)
            {
                string origLang = root.TryGetProperty("language", out var langP) && langP.ValueKind == JsonValueKind.String
                    ? (langP.GetString() ?? _selectedAudioLangCode)
                    : _selectedAudioLangCode;

                foreach (var prop in autoObj.EnumerateObject())
                {
                    if (prop.Name.Equals(origLang, StringComparison.OrdinalIgnoreCase) ||
                        prop.Name.Equals($"{origLang}-orig", StringComparison.OrdinalIgnoreCase))
                    {
                        subDict[prop.Name] = $"{prop.Name.ToUpperInvariant()} (Auto originale)";
                    }
                }
            }

            foreach (var kv in subDict.OrderBy(k => k.Key == "it" ? 0 : 1).ThenBy(k => k.Value))
            {
                _subtitleItems.Add(new SubtitleLangItem
                {
                    Code = kv.Key,
                    DisplayName = kv.Value,
                    IsChecked = false
                });
            }

            TabSubtitlesHeader.Text = $"💬 Sottotitoli ({_subtitleItems.Count})";
        }
        catch (Exception ex)
        {
            AppendLog($"[DEBUG PARSE] {ex.Message}");
        }
    }
    private static string ExtractChannelFromJson(JsonElement root)
    {
        // yt-dlp usa campi diversi a seconda del sito (YouTube, Twitch, TikTok, ecc.)
        string[] keys = { "channel", "uploader", "creator", "artist", "playlist_uploader" };
        foreach (var key in keys)
        {
            if (root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                string? val = prop.GetString();
                if (!string.IsNullOrWhiteSpace(val)) return val;
            }
        }
        return string.Empty;
    }
    private static string FormatViewsFromJson(JsonElement root)
    {
        if (root.TryGetProperty("view_count", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long views))
        {
            return views switch
            {
                >= 1_000_000_000 => $"{views / 1_000_000_000.0:F1} Mld visualizzazioni",
                >= 1_000_000 => $"{views / 1_000_000.0:F1} Mln visualizzazioni",
                >= 1_000 => $"{views / 1_000.0:F1} Mila visualizzazioni",
                _ => $"{views} visualizzazioni"
            };
        }
        return string.Empty;
    }

    private static string ExtractThumbnailFromJson(JsonElement root)
    {
        if (root.TryGetProperty("thumbnail", out var th) && th.ValueKind == JsonValueKind.String)
            return th.GetString() ?? string.Empty;

        if (root.TryGetProperty("thumbnails", out var thumbs) && thumbs.ValueKind == JsonValueKind.Array)
        {
            var last = thumbs.EnumerateArray().LastOrDefault();
            if (last.ValueKind == JsonValueKind.Object && last.TryGetProperty("url", out var u))
                return u.GetString() ?? string.Empty;
        }
        return string.Empty;
    }



    private void RefreshDownloadActivityHeatmap()
    {
        if (ActivityHeatmapGrid is null) return;

        ActivityHeatmapGrid.Children.Clear();

        // Raggruppa tutti i download per data (solo giorno)
        var countsByDate = _historyItems
            .Select(h => (h.DownloadedAt != default ? h.DownloadedAt : (File.Exists(h.FilePath) ? File.GetCreationTime(h.FilePath) : DateTime.Now)).Date)
            .GroupBy(d => d)
            .ToDictionary(g => g.Key, g => g.Count());

        DateTime today = DateTime.Today;
        // Calcola il punto di partenza (52 settimane fa, allineato alla domenica/lunedì)
        int totalCells = 52 * 7;
        DateTime startDate = today.AddDays(-(totalCells - 1));

        // UniformGrid riempie per righe (row 0..6, col 0..51), mentre il calendario scorre per colonne (settimane)
        for (int row = 0; row < 7; row++)
        {
            for (int col = 0; col < 52; col++)
            {
                DateTime cellDate = startDate.AddDays((col * 7) + row);
                countsByDate.TryGetValue(cellDate, out int count);

                string hexColor = count switch
                {
                    0 => "#2A2A2E",
                    1 => "#164E63",
                    2 => "#0284C7",
                    3 or 4 => "#00D8FF",
                    _ => "#7DD3FC"
                };

                var cell = new Border
                {
                    Width = 9,
                    Height = 9,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(1),
                    Background = new System.Windows.Media.SolidColorBrush(
                        (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hexColor)),
                    Cursor = System.Windows.Input.Cursors.Hand
                };

                string infoText = count == 0
                    ? $"{cellDate:yyyy-MM-dd} • Nessun download"
                    : $"{cellDate:yyyy-MM-dd} • {count} download";

                cell.MouseEnter += (_, _) => LblActivityHoverInfo.Text = infoText;
                ActivityHeatmapGrid.Children.Add(cell);
            }
        }

        // Calcolo 1: Downloads This Year
        int thisYearCount = countsByDate
            .Where(kv => kv.Key.Year == today.Year)
            .Sum(kv => kv.Value);
        LblStatYear.Text = thisYearCount.ToString();

        // Calcolo 2: Last 30 Days
        DateTime thirtyDaysAgo = today.AddDays(-29);
        int last30Count = countsByDate
            .Where(kv => kv.Key >= thirtyDaysAgo && kv.Key <= today)
            .Sum(kv => kv.Value);
        LblStat30Days.Text = last30Count.ToString();

        // Calcolo 3: Day Streak (giorni consecutivi fino a oggi o ieri)
        int streak = 0;
        DateTime checkDay = countsByDate.ContainsKey(today) ? today : today.AddDays(-1);
        while (countsByDate.ContainsKey(checkDay) && countsByDate[checkDay] > 0)
        {
            streak++;
            checkDay = checkDay.AddDays(-1);
        }
        LblStatStreak.Text = streak.ToString();
    }



    private void RefreshAudioBitrateCardsForLanguage(string langCode)
    {
        _audioCards.Clear();
        if (_lastParsedVideoRoot is not JsonElement root)
        {
            TabAudioHeader.Text = "🎵 Audio (0)";
            return;
        }

        if (root.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array)
        {
            var allAudio = new List<(double Abr, long Size, string Codec, string Id, string Lang)>();

            foreach (var f in formats.EnumerateArray())
            {
                string vcodec = f.TryGetProperty("vcodec", out var vc) ? (vc.GetString() ?? "none") : "none";
                string acodec = f.TryGetProperty("acodec", out var ac) ? (ac.GetString() ?? "none") : "none";
                if (vcodec != "none" || acodec == "none") continue;

                string fmtLang = f.TryGetProperty("language", out var lp) && lp.ValueKind == JsonValueKind.String
                    ? (lp.GetString()?.Split('-').FirstOrDefault()?.ToLowerInvariant() ?? "")
                    : "";

                double abr = f.TryGetProperty("abr", out var abrP) && abrP.ValueKind == JsonValueKind.Number ? abrP.GetDouble() : 128;
                long size = f.TryGetProperty("filesize", out var fs) && fs.ValueKind == JsonValueKind.Number ? fs.GetInt64()
                          : f.TryGetProperty("filesize_approx", out var fsa) && fsa.ValueKind == JsonValueKind.Number ? fsa.GetInt64() : 0;
                string id = f.TryGetProperty("format_id", out var idP) ? (idP.GetString() ?? "") : "";
                string shortCodec = acodec.Split('.').FirstOrDefault() ?? acodec;

                allAudio.Add((abr, size, shortCodec, id, fmtLang));
            }

            // Filtra per la lingua selezionata; se vuoto, usa tutte le tracce audio disponibili
            var matching = allAudio.Where(x => x.Lang.Equals(langCode, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matching.Count == 0)
                matching = allAudio;

            var ordered = matching
                .GroupBy(x => $"{Math.Round(x.Abr)}_{x.Codec}")
                .Select(g => g.OrderByDescending(x => x.Size).First())
                .OrderByDescending(x => x.Abr)
                .Take(6)
                .ToList();

            for (int i = 0; i < ordered.Count; i++)
            {
                _audioCards.Add(new AudioFormatCard
                {
                    BitrateLabel = $"{Math.Round(ordered[i].Abr)}kbps",
                    SizeText = FormatBytes(ordered[i].Size),
                    CodecText = ordered[i].Codec,
                    FormatId = ordered[i].Id,
                    IsSelected = i == 0
                });
            }
        }

        TabAudioHeader.Text = $"🎵 Audio ({_audioCards.Count})";
    }



    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "Auto";
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
        return $"{bytes / (1024.0 * 1024):F1} MB";
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        TryAutoPasteFromClipboard();
    }
    private readonly ObservableCollection<PlaylistVideoItem> _playlistItems = new();

    private void BtnRemovePlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is PlaylistVideoItem item)
        {
            _playlistItems.Remove(item);
            LblPlaylistCount.Text = $"Video nella playlist ({_playlistItems.Count}):";
            if (_playlistItems.Count == 0)
                PanelPlaylist.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnClearPlaylist_Click(object sender, RoutedEventArgs e)
    {
        _thumbCts?.Cancel();
        _playlistItems.Clear();
        LblPlaylistCount.Text = "Elementi in coda (0):";
    }

    private void BtnReloadPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(TxtUrl.Text))
        {
            TxtUrl_TextChanged(TxtUrl, null!);
        }
    }
    private void BtnRestartApp_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadCts != null && !ShowDarkConfirm(
            "Riavvia Interfaccia",
            "È in corso un download. Vuoi interromperlo e riavviare l'interfaccia?",
            "Sì, riavvia",
            "Annulla"))
        {
            return;
        }

        try { _downloadCts?.Cancel(); } catch { }

        // Salva lo stato attuale dello Sniffer prima del riavvio
        bool keepSnifferActive = ChkPillSniffer?.IsChecked == true;

        var newWindow = new MainWindow();
        if (newWindow.ChkPillSniffer != null)
            newWindow.ChkPillSniffer.IsChecked = keepSnifferActive;

        Application.Current.MainWindow = newWindow;
        newWindow.Show();
        Close();
    }



    private async void LstPlaylist_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstPlaylist.SelectedItem is not PlaylistVideoItem selected) return;

        // Aggiorna titolo e durata
        TxtVideoTitle.Text = selected.Title;
        if (!string.IsNullOrEmpty(selected.Duration) && selected.Duration != "00:00")
        {
            TxtDuration.Text = selected.Duration;
            BadgeDuration.Visibility = Visibility.Visible;
        }
        else
        {
            BadgeDuration.Visibility = Visibility.Collapsed;
        }

        // Scarica e mostra la miniatura grande a destra
        if (!string.IsNullOrEmpty(selected.ThumbnailUrl))
        {
            await UpdateThumbnailFromUrlAsync(selected.ThumbnailUrl);
        }
    }
    private async Task UpdateThumbnailFromUrlAsync(string thumbUrl)
    {
        try
        {
            byte[] bytes = await _httpClient.GetByteArrayAsync(thumbUrl);
            if (bytes == null || bytes.Length == 0) return;

            _currentOriginalThumbBytes = bytes;

            using var magick = new MagickImage(bytes);
            ImgThumbnail.Source = ConvertMagickToBitmapSource(magick);
        }
        catch
        {
            // Mantiene l'immagine precedente in caso di errore
        }
    }

    private void TryAutoPasteFromClipboard()
    {
        try
        {
            if (!Clipboard.ContainsText()) return;

            string clipText = Clipboard.GetText().Trim();

            if (Uri.TryCreate(clipText, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                if (clipText == _lastAutoPastedUrl || !BtnDownload.IsEnabled) return;

                _lastAutoPastedUrl = clipText;

                if (ChkBatchMode.IsChecked == true)
                {
                    // In modalità Batch aggiunge il link su una nuova riga se non è già presente
                    var existingLines = TxtUrl.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (!existingLines.Contains(clipText))
                    {
                        TxtUrl.AppendText((string.IsNullOrWhiteSpace(TxtUrl.Text) ? "" : Environment.NewLine) + clipText);
                        TxtUrl.ScrollToEnd();
                    }
                }
                else if (clipText != TxtUrl.Text.Trim())
                {
                    TxtUrl.Text = clipText;
                }
            }
        }
        catch
        {
        }
    }


    private void LoadDefaultThumbnail()
    {
        BadgeDuration.Visibility = Visibility.Collapsed;
        TxtVideoSubtitle.Visibility = Visibility.Collapsed;
        ImgThumbnail.Source = null;
    }


    private void BtnClearUrl_Click(object sender, RoutedEventArgs e)
    {
        TxtUrl.Clear();
        TxtUrl.Focus();
        ImgThumbnail.Source = null;
    }

    private async void TxtUrl_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool isBatch = ChkBatchMode.IsChecked == true;
        string url = TxtUrl.Text.Trim();
        _thumbCts?.Cancel();
        _thumbCts = new CancellationTokenSource();
        var token = _thumbCts.Token;
        _sniffedStreamUrl = null;
        _sniffedReferer = null;
        _sniffedUserAgent = null;
        // 1. MODALITÀ BATCH: Gestisce sia link singoli multipli che playlist
        if (isBatch)
        {
            var lines = url.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                           .Select(l => l.Trim())
                           .Where(l => Uri.TryCreate(l, UriKind.Absolute, out _))
                           .Distinct()
                           .ToList();

            if (lines.Count == 0)
            {
                _playlistItems.Clear();
                PanelPlaylist.Visibility = Visibility.Collapsed;
                return;
            }

            try
            {
                await Task.Delay(500, token);
                await LoadBatchItemsAsync(lines, token);
            }
            catch (OperationCanceledException) { }
            return;
        }

        // 2. MODALITÀ SINGOLA: Carica anteprima, miniatura e formati
        PanelPlaylist.Visibility = Visibility.Collapsed;
        _playlistItems.Clear();

        if (!Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            LoadDefaultThumbnail();
            TxtVideoTitle.Text = "Copia un link dal browser per l'incolla automatico";
            return;
        }

        try
        {
            await Task.Delay(500, token);
            TxtVideoTitle.Text = "Caricamento anteprima...";
            await FetchAndDisplayThumbnailAsync(url, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppendLog($"[ERRORE ANTEPRIMA] {ex.Message}");
            LoadDefaultThumbnail();
            TxtVideoTitle.Text = "Anteprima non disponibile";
        }
    }





    private async Task LoadBatchItemsAsync(
        List<string> inputUrls,
        CancellationToken token)
    {
        PanelPlaylist.Visibility = Visibility.Visible;
        _playlistItems.Clear();

        string ytDlpPath = Path.Combine(
            AppContext.BaseDirectory, "bin", "yt-dlp.exe");

        if (!File.Exists(ytDlpPath))
        {
            AppendLog("[PLAYLIST] yt-dlp.exe non trovato: " + ytDlpPath);
            LblPlaylistCount.Text = "Errore: yt-dlp non trovato";
            return;
        }

        int index = 1;

        foreach (string link in inputUrls)
        {
            token.ThrowIfCancellationRequested();

            bool isPlaylist =
                link.Contains("list=", StringComparison.OrdinalIgnoreCase) ||
                link.Contains("/playlist", StringComparison.OrdinalIgnoreCase);

            var siteFavicon = await GetFaviconForUrlAsync(link);

            if (!isPlaylist)
            {
                var item = new PlaylistVideoItem
                {
                    Index = index++,
                    Url = link,
                    Title = link,
                    Duration = "...",
                    Favicon = siteFavicon
                };

                _playlistItems.Add(item);
                LblPlaylistCount.Text =
                    $"Elementi in coda ({_playlistItems.Count}):";

                _ = FetchSingleBatchItemInfoAsync(item, token);
                continue;
            }

            LblPlaylistCount.Text = "Espansione playlist in corso...";
            AppendLog("[PLAYLIST] Caricamento: " + link);

            var psi = new ProcessStartInfo
            {
                FileName = ytDlpPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            psi.ArgumentList.Add("--flat-playlist");
            psi.ArgumentList.Add("--dump-json");
            psi.ArgumentList.Add("--ignore-errors");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--yes-playlist");

            string browserCookie =
                (CmbBrowserCookies?.SelectedItem as ComboBoxItem)?
                .Tag?.ToString() ?? "none";

            if (!string.IsNullOrEmpty(browserCookie) &&
                browserCookie != "none")
            {
                psi.ArgumentList.Add("--cookies-from-browser");
                psi.ArgumentList.Add(browserCookie);
            }

            string denoPath = Path.Combine(
                AppContext.BaseDirectory, "bin", "deno.exe");

            if (File.Exists(denoPath))
            {
                psi.ArgumentList.Add("--js-runtimes");
                psi.ArgumentList.Add($"deno:{denoPath}");
            }

            psi.ArgumentList.Add(link);

            try
            {
                using var proc = Process.Start(psi);

                if (proc == null)
                    throw new Exception("Impossibile avviare yt-dlp.");

                using var reg = token.Register(() =>
                {
                    try
                    {
                        if (!proc.HasExited)
                            proc.Kill(true);
                    }
                    catch { }
                });

                // Legge contemporaneamente stdout e stderr
                var stderrTask = proc.StandardError.ReadToEndAsync(token);

                string? line;

                while ((line = await proc.StandardOutput.ReadLineAsync(token)) != null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;

                        string? videoUrl = null;

                        if (root.TryGetProperty("webpage_url", out var wp))
                            videoUrl = wp.GetString();

                        if (string.IsNullOrWhiteSpace(videoUrl) &&
                            root.TryGetProperty("original_url", out var op))
                            videoUrl = op.GetString();

                        if (string.IsNullOrWhiteSpace(videoUrl) &&
                            root.TryGetProperty("url", out var up))
                            videoUrl = up.GetString();

                        // Fallback per gli identificativi YouTube
                        if (!string.IsNullOrWhiteSpace(videoUrl) &&
                            !videoUrl.StartsWith("http",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            videoUrl =
                                "https://www.youtube.com/watch?v=" +
                                Uri.EscapeDataString(videoUrl);
                        }

                        if (string.IsNullOrWhiteSpace(videoUrl))
                            continue;

                        string title =
                            root.TryGetProperty("title", out var tp)
                            ? tp.GetString() ?? $"Video {index}"
                            : $"Video {index}";

                        string duration = FormatDurationFromJson(root);

                        _playlistItems.Add(new PlaylistVideoItem
                        {
                            Index = index++,
                            Url = videoUrl,
                            Title = title,
                            ChannelName = ExtractChannelFromJson(root),
                            ViewCountText = FormatViewsFromJson(root),
                            ThumbnailUrl = ExtractThumbnailFromJson(root),
                            Duration = duration,
                            Favicon = siteFavicon
                        });

                        LblPlaylistCount.Text =
                            $"Video nella playlist ({_playlistItems.Count}):";
                    }
                    catch (JsonException ex)
                    {
                        AppendLog("[PLAYLIST JSON] " + ex.Message);
                    }
                }

                await proc.WaitForExitAsync(token);

                string stderr = await stderrTask;

                if (!string.IsNullOrWhiteSpace(stderr))
                    AppendLog("[YT-DLP PLAYLIST] " + stderr.Trim());

                AppendLog(
                    $"[PLAYLIST] Terminato. Codice: {proc.ExitCode}. " +
                    $"Video: {_playlistItems.Count}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppendLog("[ERRORE PLAYLIST] " + ex.Message);
            }
        }

        LblPlaylistCount.Text =
            $"Video nella playlist ({_playlistItems.Count}):";

        if (_playlistItems.Count == 0)
        {
            AppendLog("[PLAYLIST] Nessun video caricato.");
            LblPlaylistCount.Text = "Playlist vuota o errore di caricamento";
        }
    }


    private static string FormatDurationFromJson(System.Text.Json.JsonElement root)
    {
        if (root.TryGetProperty("duration", out var d) &&
            d.ValueKind == System.Text.Json.JsonValueKind.Number &&
            d.TryGetDouble(out double sec))
        {
            var ts = TimeSpan.FromSeconds(sec);
            return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
        }
        return "00:00";
    }

    private async Task FetchAndDisplayThumbnailAsync(string videoUrl, CancellationToken token)
    {
        string cleanUrl = videoUrl;
        if (cleanUrl.Contains("://youtube.com", StringComparison.OrdinalIgnoreCase) &&
            cleanUrl.Contains("&list=", StringComparison.OrdinalIgnoreCase))
        {
            int listIdx = cleanUrl.IndexOf("&list=", StringComparison.OrdinalIgnoreCase);
            if (listIdx > 0) cleanUrl = cleanUrl.Substring(0, listIdx);
        }
        try
        {
            if (!string.IsNullOrWhiteSpace(cleanUrl))
                await File.WriteAllTextAsync(_lastUrlFilePath, cleanUrl, token);
        }
        catch { }

        // 1. CARICAMENTO ISTANTANEO MINIATURA YOUTUBE DALL'ID URL
        bool thumbAlreadyLoaded = false;
        string? urlYtId = ExtractYouTubeVideoId(cleanUrl);

        if (!string.IsNullOrEmpty(urlYtId))
        {
            string[] candidateUrls =
            {
            $"https://ytimg.com{urlYtId}/maxresdefault.jpg",
            $"https://ytimg.com{urlYtId}/hqdefault.jpg"
        };

            foreach (var thumbUrl in candidateUrls)
            {
                try
                {
                    using var response = await _httpClient.GetAsync(thumbUrl, token);
                    if (!response.IsSuccessStatusCode) continue;

                    byte[] fastBytes = await response.Content.ReadAsByteArrayAsync(token);
                    if (fastBytes != null && fastBytes.Length > 2000)
                    {
                        _currentOriginalThumbBytes = fastBytes;

                        var bmp = new BitmapImage();
                        using (var ms = new MemoryStream(fastBytes))
                        {
                            bmp.BeginInit();
                            bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.StreamSource = ms;
                            bmp.EndInit();
                            bmp.Freeze();
                        }

                        ImgThumbnail.Source = bmp;
                        ImgThumbnail.Visibility = Visibility.Visible;
                        thumbAlreadyLoaded = true;
                        break;
                    }
                }
                catch { }
            }
        }

        // SE L'UTENTE HA FORZATO LA PILLOLA "🌐 SNIFFER WEB", SALTA DIRETTAMENTE ALLO SNIFFER
        if (ChkPillSniffer?.IsChecked == true && string.IsNullOrEmpty(urlYtId))
        {
            await TrySniffAndPopulateCardAsync(cleanUrl, thumbAlreadyLoaded, token);
            return;
        }

        // 2. ANALISI COMPLETA CON YT-DLP PER TITOLO, DURATA, RISOLUZIONI, AUDIO E SOTTOTITOLI
        string ytDlpPath = Path.Combine(AppContext.BaseDirectory, "bin", "yt-dlp.exe");
        if (!File.Exists(ytDlpPath))
        {
            if (!thumbAlreadyLoaded)
            {
                _currentOriginalThumbBytes = null;
                LoadDefaultThumbnail();
            }
            return;
        }

        var psi = new ProcessStartInfo
        {
            FileName = ytDlpPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--dump-single-json");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--skip-download");
        psi.ArgumentList.Add("--no-warnings");

        string browserCookie = (CmbBrowserCookies?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "none";
        if (!string.IsNullOrEmpty(browserCookie) && browserCookie != "none")
        {
            psi.ArgumentList.Add("--cookies-from-browser");
            psi.ArgumentList.Add(browserCookie);
        }
        string denoPath = Path.Combine(AppContext.BaseDirectory, "bin", "deno.exe");
        if (File.Exists(denoPath))
        {
            psi.ArgumentList.Add("--js-runtimes");
            psi.ArgumentList.Add($"deno:{denoPath}");
        }

        psi.ArgumentList.Add(cleanUrl);

        using var process = Process.Start(psi);
        if (process is null) return;

        var stdoutTask = process.StandardOutput.ReadToEndAsync(token);
        var stderrTask = process.StandardError.ReadToEndAsync(token);
        await Task.WhenAll(stdoutTask, stderrTask);
        await process.WaitForExitAsync(token);

        string jsonOutput = stdoutTask.Result;

        // FALLBACK AUTOMATICO: Se yt-dlp fallisce, avvia WebView2 per cercare stream nascosti
        if (string.IsNullOrWhiteSpace(jsonOutput))
        {
            if (!string.IsNullOrWhiteSpace(stderrTask.Result))
                AppendLog($"[YT-DLP] {stderrTask.Result.Trim()}");

            await TrySniffAndPopulateCardAsync(cleanUrl, thumbAlreadyLoaded, token);
            return;
        }

        string cleanJson = jsonOutput
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.TrimStart().StartsWith("{")) ?? jsonOutput;

        using var doc = JsonDocument.Parse(cleanJson);
        var root = doc.RootElement;

        PopulateMediaCardsFromJson(root);

        string title = root.TryGetProperty("title", out var titleProp)
            ? titleProp.GetString() ?? "Titolo sconosciuto"
            : "Titolo sconosciuto";
        TxtVideoTitle.Text = title;
        string channel = ExtractChannelFromJson(root);
        string views = FormatViewsFromJson(root);
        string subInfo = string.Join(" • ", new[] { channel, views }.Where(s => !string.IsNullOrWhiteSpace(s)));

        if (!string.IsNullOrEmpty(subInfo))
        {
            TxtVideoSubtitle.Text = subInfo;
            TxtVideoSubtitle.Visibility = Visibility.Visible;
        }
        else
        {
            TxtVideoSubtitle.Visibility = Visibility.Collapsed;
        }

        if (root.TryGetProperty("duration", out var durProp) && durProp.ValueKind == JsonValueKind.Number)
        {
            double seconds = durProp.GetDouble();
            var time = TimeSpan.FromSeconds(seconds);
            TxtDuration.Text = time.TotalHours >= 1
                ? time.ToString(@"h\:mm\:ss")
                : time.ToString(@"mm\:ss");
            BadgeDuration.Visibility = Visibility.Visible;
        }
        else if (root.TryGetProperty("duration_string", out var durStrProp) && !string.IsNullOrWhiteSpace(durStrProp.GetString()))
        {
            TxtDuration.Text = durStrProp.GetString();
            BadgeDuration.Visibility = Visibility.Visible;
        }
        else
        {
            BadgeDuration.Visibility = Visibility.Collapsed;
        }

        // 3. SE NON ERA YOUTUBE (O NON ANCORA CARICATA), SCARICA LA MINIATURA DAL JSON
        if (!thumbAlreadyLoaded)
        {
            string? bestThumbUrl = null;
            if (root.TryGetProperty("thumbnails", out var thumbsProp) && thumbsProp.ValueKind == JsonValueKind.Array)
            {
                int maxWidth = -1;
                foreach (var thumb in thumbsProp.EnumerateArray())
                {
                    if (thumb.TryGetProperty("url", out var urlProp))
                    {
                        string? currentUrl = urlProp.GetString();
                        if (string.IsNullOrEmpty(currentUrl)) continue;

                        int width = thumb.TryGetProperty("width", out var wProp) && wProp.ValueKind == JsonValueKind.Number
                            ? wProp.GetInt32()
                            : 0;

                        bool isWebp = currentUrl.Contains(".webp", StringComparison.OrdinalIgnoreCase);
                        int score = isWebp ? width - 10000 : width;

                        if (score >= maxWidth)
                        {
                            maxWidth = score;
                            bestThumbUrl = currentUrl;
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(bestThumbUrl) && root.TryGetProperty("thumbnail", out var singleThumbProp))
            {
                bestThumbUrl = singleThumbProp.GetString();
            }

            byte[]? imageBytes = null;
            if (!string.IsNullOrEmpty(bestThumbUrl))
            {
                try { imageBytes = await _httpClient.GetByteArrayAsync(bestThumbUrl, token); }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            if (imageBytes != null && imageBytes.Length > 0)
            {
                _currentOriginalThumbBytes = imageBytes;
                using var magickImage = new MagickImage(imageBytes);
                magickImage.FilterType = FilterType.Lanczos;
                magickImage.Resize(640, 360);
                magickImage.UnsharpMask(0, 1.0, 0.8, 0.05);

                ImgThumbnail.Source = ConvertMagickToBitmapSource(magickImage);
            }
            else
            {
                LoadDefaultThumbnail();
            }
        }
    }
    private async Task TrySniffAndPopulateCardAsync(string pageUrl, bool thumbAlreadyLoaded, CancellationToken token)
    {
        AppendLog("[SNIFFER] Avvio browser invisibile per intercettare flussi .m3u8 / .mp4...");
        TxtVideoTitle.Text = "🌐 Ricerca flusso video nascosto nella pagina...";

        var (sniffedUrl, referer, userAgent, pageTitle) = await SniffVideoStreamWithWebViewAsync(pageUrl, token);

        // Se il browser invisibile non trova nulla, apre la finestra interattiva per permetterti di premere Play
        if (string.IsNullOrEmpty(sniffedUrl) && !token.IsCancellationRequested)
        {
            AppendLog("[SNIFFER] Nessun avvio automatico rilevato. Apertura finestra browser interattiva...");
            TxtVideoTitle.Text = "🌐 Premi Play nella finestra aperta per catturare il video...";
            (sniffedUrl, referer, userAgent, pageTitle) = await SniffInteractiveWindowAsync(pageUrl, token);
        }

        if (!string.IsNullOrEmpty(sniffedUrl))
        {
            _sniffedStreamUrl = sniffedUrl;
            _sniffedReferer = referer;
            _sniffedUserAgent = userAgent;

            string cleanTitle = string.IsNullOrWhiteSpace(pageTitle) ? "Flusso Video Rilevato" : pageTitle.Trim();
            TxtVideoTitle.Text = $"🌐 {cleanTitle}";
            AppendLog($"[SNIFFER OK] Trovato: {sniffedUrl}");

            _videoCards.Clear();
            _audioCards.Clear();
            _subtitleItems.Clear();

            string streamType = sniffedUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ? "HLS"
                              : sniffedUrl.Contains(".mpd", StringComparison.OrdinalIgnoreCase) ? "DASH"
                              : "MP4";

            _videoCards.Add(new VideoFormatCard
            {
                ResolutionLabel = "WEB",
                SizeText = $"{streamType} Stream",
                FpsText = "Auto",
                CodecText = streamType,
                FormatFilter = "best",
                IsBest = true,
                IsSelected = true
            });

            TabVideoHeader.Text = "🎬 Video (1)";
            TabAudioHeader.Text = "🎵 Audio (0)";
            TabSubtitlesHeader.Text = "💬 Sottotitoli (0)";
            BadgeDuration.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (!thumbAlreadyLoaded) LoadDefaultThumbnail();
            TxtVideoTitle.Text = "Nessun flusso video rilevato nella pagina";
            AppendLog("[SNIFFER] Operazione annullata o nessun flusso video trovato.");
        }
    }

    private async Task<(string? StreamUrl, string? Referer, string? UserAgent, string? PageTitle)> SniffInteractiveWindowAsync(string pageUrl, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<(string?, string?, string?, string?)>();
        const string defaultUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";

        await Dispatcher.InvokeAsync(async () =>
        {
            Window? popup = null;
            WebView2? webView = null;

            try
            {
                popup = new Window
                {
                    Title = "🌐 Sniffer Interattivo — Avvia il video (Play) per catturare il flusso",
                    Width = 960,
                    Height = 620,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = this,
                    Background = new System.Windows.Media.SolidColorBrush(
                        (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#181818"))
                };

                webView = new WebView2();
                popup.Content = webView;

                popup.Closed += (_, _) =>
                {
                    if (!tcs.Task.IsCompleted)
                        tcs.TrySetResult((null, null, null, null));
                    try { webView?.Dispose(); } catch { }
                };

                popup.Show();

                string userDataDir = Path.Combine(Path.GetTempPath(), "AL_DL_WebView2");
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
                await webView.EnsureCoreWebView2Async(env);

                webView.CoreWebView2.IsMuted = true;
                webView.CoreWebView2.Settings.UserAgent = defaultUa;

                // Blocca l'apertura di fastidiose finestre pop-up pubblicitarie durante il click su Play
                webView.CoreWebView2.NewWindowRequested += (s, args) =>
                {
                    args.Handled = true;
                };

                void CheckAndCapture(string url, string referer, string? contentType = null)
                {
                    if (tcs.Task.IsCompleted || string.IsNullOrWhiteSpace(url)) return;
                    string lower = url.ToLowerInvariant();
                    if (lower.StartsWith("blob:") || lower.StartsWith("data:")) return;

                    bool byUrl = lower.Contains(".m3u8") ||
                                 lower.Contains(".mpd") ||
                                 lower.Contains("m3u8?") ||
                                 (lower.Contains(".mp4") && !lower.Contains("preview") && !lower.Contains("thumb"));

                    bool byMime = !string.IsNullOrEmpty(contentType) &&
                                  (contentType.Contains("mpegurl") ||
                                   contentType.Contains("dash+xml") ||
                                   contentType.Contains("video/mp4") ||
                                   contentType.Contains("video/webm"));

                    if (byUrl || byMime)
                    {
                        string title = webView?.CoreWebView2?.DocumentTitle ?? "Video intercettato";
                        tcs.TrySetResult((url, referer, defaultUa, title));
                        Dispatcher.InvokeAsync(() => { try { popup?.Close(); } catch { } });
                    }
                }

                webView.CoreWebView2.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                webView.CoreWebView2.WebResourceRequested += (s, args) =>
                {
                    string referer = args.Request.Headers.Contains("Referer")
                        ? args.Request.Headers.GetHeader("Referer")
                        : pageUrl;
                    CheckAndCapture(args.Request.Uri, referer);
                };

                webView.CoreWebView2.WebResourceResponseReceived += (s, args) =>
                {
                    try
                    {
                        string ct = args.Response.Headers.Contains("Content-Type")
                            ? args.Response.Headers.GetHeader("Content-Type").ToLowerInvariant()
                            : string.Empty;
                        string referer = args.Request.Headers.Contains("Referer")
                            ? args.Request.Headers.GetHeader("Referer")
                            : pageUrl;
                        CheckAndCapture(args.Request.Uri, referer, ct);
                    }
                    catch { }
                };

                webView.CoreWebView2.Navigate(pageUrl);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
                try { popup?.Close(); } catch { }
            }
        });

        using var reg = token.Register(() => tcs.TrySetCanceled());
        return await tcs.Task;
    }


    private async Task<(string? StreamUrl, string? Referer, string? UserAgent, string? PageTitle)> SniffVideoStreamWithWebViewAsync(string pageUrl, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<(string?, string?, string?, string?)>();
        WebView2? webView = null;
        const string defaultUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";

        await Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                string userDataDir = Path.Combine(Path.GetTempPath(), "AL_DL_WebView2");
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);

                webView = new WebView2 { Width = 1280, Height = 720, Visibility = Visibility.Collapsed };
                await webView.EnsureCoreWebView2Async(env);

                webView.CoreWebView2.IsMuted = true;
                webView.CoreWebView2.Settings.UserAgent = defaultUa;

                // 1. Controlla l'URL della richiesta
                webView.CoreWebView2.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                webView.CoreWebView2.WebResourceRequested += (s, args) =>
                {
                    string reqUrl = args.Request.Uri;
                    string lower = reqUrl.ToLowerInvariant();

                    bool isStreamUrl = !lower.StartsWith("blob:") &&
                                       (lower.Contains(".m3u8") ||
                                        lower.Contains(".mpd") ||
                                        lower.Contains("m3u8?") ||
                                        (lower.Contains(".mp4") && !lower.Contains("preview") && !lower.Contains("thumb")));

                    if (isStreamUrl && !tcs.Task.IsCompleted)
                    {
                        string referer = args.Request.Headers.Contains("Referer")
                            ? args.Request.Headers.GetHeader("Referer")
                            : pageUrl;

                        string title = webView?.CoreWebView2?.DocumentTitle ?? "Video intercettato";
                        tcs.TrySetResult((reqUrl, referer, defaultUa, title));
                    }
                };

                // 2. Controlla il Content-Type della risposta (cattura flussi HLS/MP4 senza estensione nell'URL!)
                webView.CoreWebView2.WebResourceResponseReceived += (s, args) =>
                {
                    if (tcs.Task.IsCompleted) return;
                    string resUrl = args.Request.Uri;
                    if (resUrl.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) return;

                    try
                    {
                        if (args.Response.Headers.Contains("Content-Type"))
                        {
                            string contentType = args.Response.Headers.GetHeader("Content-Type").ToLowerInvariant();
                            bool isVideoMime = contentType.Contains("mpegurl") ||       // application/vnd.apple.mpegurl o x-mpegurl
                                               contentType.Contains("dash+xml") ||      // application/dash+xml
                                               contentType.Contains("video/mp4") ||
                                               contentType.Contains("video/webm");

                            if (isVideoMime)
                            {
                                string referer = args.Request.Headers.Contains("Referer")
                                    ? args.Request.Headers.GetHeader("Referer")
                                    : pageUrl;

                                string title = webView?.CoreWebView2?.DocumentTitle ?? "Video intercettato";
                                tcs.TrySetResult((resUrl, referer, defaultUa, title));
                            }
                        }
                    }
                    catch { }
                };

                // 3. Chiude banner cookie e clicca su video/player anche dentro gli iframe
                webView.CoreWebView2.NavigationCompleted += async (s, args) =>
                {
                    if (!args.IsSuccess || tcs.Task.IsCompleted) return;

                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        await Task.Delay(2500);
                        if (tcs.Task.IsCompleted || webView?.CoreWebView2 == null) break;

                        try
                        {
                            string autoClickScript = @"
                            (function() {
                                // Prova a chiudere banner cookie comuni
                                const cookieBtns = Array.from(document.querySelectorAll('button, a'))
                                    .filter(el => /accetta|accept|agree|consent|ok|chiudi/i.test(el.innerText));
                                if (cookieBtns.length > 0) cookieBtns[0].click();

                                // Prova ad avviare il player nella pagina principale
                                const target = document.querySelector('video, .vjs-big-play-button, .jw-icon-display, [class*=""play""], [aria-label*=""Play""]');
                                if (target) target.click();

                                // Prova a cliccare al centro degli iframe video
                                const iframes = document.querySelectorAll('iframe');
                                iframes.forEach(f => {
                                    if (f.offsetWidth > 200 && f.offsetHeight > 150) {
                                        f.click();
                                    }
                                });
                            })();";
                            await webView.CoreWebView2.ExecuteScriptAsync(autoClickScript);
                        }
                        catch { }
                    }
                };

                webView.CoreWebView2.Navigate(pageUrl);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        using var reg = token.Register(() => tcs.TrySetCanceled());
        var timeoutTask = Task.Delay(TimeSpan.FromSeconds(22), token);

        var completed = await Task.WhenAny(tcs.Task, timeoutTask);

        await Dispatcher.InvokeAsync(() =>
        {
            try { webView?.Dispose(); } catch { }
        });

        if (completed == tcs.Task && tcs.Task.IsCompletedSuccessfully)
            return await tcs.Task;

        return (null, null, null, null);
    }





    private static string? ExtractYouTubeVideoId(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        string host = uri.Host.ToLowerInvariant();

        if (host.Contains("youtu.be"))
        {
            return uri.AbsolutePath.Trim('/').Split('/').FirstOrDefault();
        }

        if (host.Contains("youtube.com"))
        {
            if (uri.AbsolutePath.StartsWith("/shorts/", StringComparison.OrdinalIgnoreCase) ||
                uri.AbsolutePath.StartsWith("/live/", StringComparison.OrdinalIgnoreCase) ||
                uri.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase))
            {
                return uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault();
            }

            string query = uri.Query.TrimStart('?');
            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("v=", StringComparison.OrdinalIgnoreCase))
                    return part.Substring(2);
            }
        }

        return null;
    }


    private void BorderThumbnail_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
        if (_currentOriginalThumbBytes is null || _currentOriginalThumbBytes.Length == 0) return;

        try
        {
            // Crea un nome file sicuro basato sul titolo del video
            string rawTitle = string.IsNullOrWhiteSpace(TxtVideoTitle.Text) ? "miniatura" : TxtVideoTitle.Text;
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                rawTitle = rawTitle.Replace(c, '_');
            }
            if (rawTitle.Length > 60) rawTitle = rawTitle.Substring(0, 60).Trim();

            string tempFilePath = Path.Combine(Path.GetTempPath(), $"{rawTitle}.jpg");

            // Converte l'immagine originale (es. WebP) in JPG standard con Magick.NET
            using (var magickImage = new MagickImage(_currentOriginalThumbBytes))
            {
                magickImage.Quality = 95;
                magickImage.Write(tempFilePath, MagickFormat.Jpg);
            }

            // Avvia il Drag & Drop nativo di Windows verso Esplora File / Desktop
            var dataObject = new DataObject(DataFormats.FileDrop, new string[] { tempFilePath });
            DragDrop.DoDragDrop(BorderThumbnail, dataObject, DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERRORE DRAG & DROP] {ex.Message}");
        }
    }
    private void BorderThumbnail_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            string firstUrl = TxtUrl.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(u => u.Trim())
                .FirstOrDefault(u => Uri.TryCreate(u, UriKind.Absolute, out _)) ?? string.Empty;

            if (!string.IsNullOrEmpty(firstUrl))
            {
                Process.Start(new ProcessStartInfo(firstUrl) { UseShellExecute = true });
            }
        }
    }

    private static BitmapSource ConvertMagickToBitmapSource(MagickImage magickImage)
    {
        using var memStream = new MemoryStream();
        magickImage.Format = MagickFormat.Png;
        magickImage.Write(memStream);
        memStream.Position = 0;

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = memStream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
    private void ChkBatchMode_Changed(object sender, RoutedEventArgs e)
    {
        bool isBatch = ChkBatchMode.IsChecked == true;

        if (isBatch)
        {
            _thumbCts?.Cancel();
            LoadDefaultThumbnail();

            BorderThumbnail.Visibility = Visibility.Collapsed;
            ColThumbnail.Width = new GridLength(0);
            PanelLeftControls.Margin = new Thickness(0);

            LblUrlTitle.Text = "Lista URL (un link per riga):";
            TxtUrl.Height = 95;
            TxtUrl.AcceptsReturn = true;
            TxtUrl.VerticalContentAlignment = VerticalAlignment.Top;
            TxtUrl.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            TxtVideoTitle.Text = "Modalità Batch attiva: ogni link copiato verrà aggiunto in coda";

            // Se c'è già un link di playlist nella casella, avvia subito il caricamento della lista
            if (!string.IsNullOrWhiteSpace(TxtUrl.Text))
            {
                TxtUrl_TextChanged(TxtUrl, null!);
            }
        }
        else
        {
            // Nasconde e svuota la lista playlist quando torni a video singolo
            PanelPlaylist.Visibility = Visibility.Collapsed;
            _playlistItems.Clear();

            BorderThumbnail.Visibility = Visibility.Visible;
            ColThumbnail.Width = new GridLength(320);
            PanelLeftControls.Margin = new Thickness(0, 0, 15, 0);

            LblUrlTitle.Text = "URL del video o playlist:";
            TxtUrl.Height = 30;
            TxtUrl.AcceptsReturn = false;
            TxtUrl.VerticalContentAlignment = VerticalAlignment.Center;
            TxtUrl.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;

            // Estrae solo il primo link valido dalla lista ed elimina tutti gli altri
            string firstUrl = TxtUrl.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(u => u.Trim())
                .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u)) ?? string.Empty;

            bool textChanged = TxtUrl.Text != firstUrl;
            TxtUrl.Text = firstUrl;

            if (!textChanged)
            {
                if (Uri.TryCreate(firstUrl, UriKind.Absolute, out _))
                {
                    TxtUrl_TextChanged(TxtUrl, null!);
                }
                else
                {
                    TxtVideoTitle.Text = "Copia un link dal browser per l'incolla automatico";
                }
            }
        }
    }




    private void SaveUrlsToHistoryFile(IEnumerable<string> urls)
    {
        try
        {
            string historyFilePath = Path.Combine(AppContext.BaseDirectory, "cronologia_link.txt");

            var existingContent = File.Exists(historyFilePath)
                ? File.ReadAllText(historyFilePath)
                : string.Empty;

            var newEntries = new List<string>();

            foreach (var url in urls)
            {
                if (!existingContent.Contains(url, StringComparison.OrdinalIgnoreCase))
                {
                    newEntries.Add(url);
                }
            }

            if (newEntries.Count > 0)
            {
                File.AppendAllLines(historyFilePath, newEntries);
                AppendLog($"[AL_DL] Cronologia salvata nella root: {historyFilePath}");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[AVVISO CRONOLOGIA] Impossibile salvare i link: {ex.Message}");
        }
    }
    private static readonly Dictionary<string, System.Windows.Media.ImageSource?> _faviconCache = new(StringComparer.OrdinalIgnoreCase);

    private async Task<System.Windows.Media.ImageSource?> GetFaviconForUrlAsync(string videoUrl)
    {
        if (!Uri.TryCreate(videoUrl, UriKind.Absolute, out var uri)) return null;
        string host = uri.Host;

        if (_faviconCache.TryGetValue(host, out var cached))
            return cached;

        try
        {
            var ub = new UriBuilder
            {
                Scheme = "https",
                Host = "www.google.com",
                Path = "s2/favicons",
                Query = $"domain={Uri.EscapeDataString(host)}&sz=32"
            };

            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");

            byte[] bytes = await http.GetByteArrayAsync(ub.Uri);

            using var magick = new ImageMagick.MagickImage(bytes);
            magick.Format = ImageMagick.MagickFormat.Png;
            byte[] pngBytes = magick.ToByteArray();

            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            using (var ms = new MemoryStream(pngBytes))
            {
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
            }

            _faviconCache[host] = bmp;
            return bmp;
        }
        catch (Exception ex)
        {
            AppendLog($"[FAVICON DEBUG] Errore per {host}: {ex.Message}");
            _faviconCache[host] = null;
            return null;
        }
    }

    private async Task FetchSingleBatchItemInfoAsync(PlaylistVideoItem item, CancellationToken token)
    {
        string ytDlpPath = Path.Combine(AppContext.BaseDirectory, "bin", "yt-dlp.exe");
        if (!File.Exists(ytDlpPath)) return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ytDlpPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--dump-json");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add(item.Url);

            using var proc = Process.Start(psi);
            if (proc == null) return;

            string json = await proc.StandardOutput.ReadToEndAsync(token);
            await proc.WaitForExitAsync(token);

            if (!string.IsNullOrWhiteSpace(json))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var root = doc.RootElement;

                string title = root.TryGetProperty("title", out var t) ? (t.GetString() ?? item.Url) : item.Url;
                string durationStr = "00:00";
                if (root.TryGetProperty("duration", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.Number && d.TryGetDouble(out double sec))
                {
                    var ts = TimeSpan.FromSeconds(sec);
                    durationStr = ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
                }

                item.Title = title;
                item.Duration = durationStr;
                item.ChannelName = ExtractChannelFromJson(root);
                item.ViewCountText = FormatViewsFromJson(root);
                item.ThumbnailUrl = ExtractThumbnailFromJson(root);

                LstPlaylist.Items.Refresh();

            }
        }
        catch
        {
            item.Duration = "N/A";
            LstPlaylist.Items.Refresh();
        }
    }

    private (List<string> Args, string BadgeLabel) BuildArgumentsFromSelectedCards(bool isBatchMode)
    {
        var args = new List<string>
{
    isBatchMode ? "--yes-playlist" : "--no-playlist"
};

        if (ChkPillUnsafeExt?.IsChecked == true)
        {
            args.Add("--compat-options");
            args.Add("allow-unsafe-ext");
        }


        string browserCookie = (CmbBrowserCookies?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "none";
        if (!string.IsNullOrEmpty(browserCookie) && browserCookie != "none")
        {
            args.Add("--cookies-from-browser");
            args.Add(browserCookie);
        }

        string badge = "1080P MKV";
        // Aggiunto /best finale come fallback per siti che non hanno tracce solo-audio
        string langFilter = $"(bestaudio[language^={_selectedAudioLangCode}]/bestaudio/best)";

        if (SubFormatTabs.SelectedIndex == 1)
        {
            var audioCard = _audioCards.FirstOrDefault(x => x.IsSelected);
            string fmt = (audioCard != null && !string.IsNullOrEmpty(audioCard.FormatId))
                ? $"{audioCard.FormatId}/{langFilter}"
                : langFilter;

            if (RbAudioMp3192?.IsChecked == true)
            {
                badge = "MP3 192K";
                args.AddRange(new[] { "-f", fmt, "-x", "--audio-format", "mp3", "--audio-quality", "192K", "--embed-thumbnail", "--convert-thumbnails", "jpg", "--embed-metadata" });
            }
            else if (RbAudioM4a?.IsChecked == true)
            {
                badge = "M4A";
                args.AddRange(new[] { "-f", fmt, "-x", "--audio-format", "m4a", "--embed-metadata" });
            }
            else
            {
                badge = "MP3 MAX";
                args.AddRange(new[] { "-f", fmt, "-x", "--audio-format", "mp3", "--audio-quality", "0", "--embed-thumbnail", "--convert-thumbnails", "jpg", "--embed-metadata" });
            }
        }
        else
        {
            // SCHEDA VIDEO: combina la card risoluzione scelta con il profilo contenitore (MKV / MP4 / Old TV / No Audio)
            var videoCard = _videoCards.FirstOrDefault(x => x.IsSelected);
            string resLabel = videoCard?.ResolutionLabel ?? "1080P";
            string videoFilter = videoCard?.FormatFilter ?? "bestvideo[height<=1080]";

            if (RbVideoNoAudio?.IsChecked == true)
            {
                badge = $"{resLabel} NO AUDIO";
                args.AddRange(new[] { "-f", videoFilter, "--remux-video", "mp4" });
            }
            else if (RbVideoCompatible?.IsChecked == true)
            {
                // Forza stream nativi H.264 (avc1) + AAC (m4a) per massima compatibilità senza ricodifica
                string compatVideo = videoFilter.Replace("bestvideo", "bestvideo[vcodec^=avc1]");
                string compatAudio = $"(bestaudio[acodec^=mp4a][language^={_selectedAudioLangCode}]/bestaudio[language^={_selectedAudioLangCode}]/bestaudio[acodec^=mp4a]/bestaudio)";
                badge = $"{resLabel} COMPAT";
                args.AddRange(new[]
                {
                "-f", $"{compatVideo}+{compatAudio}/best[ext=mp4]/best",
                "--merge-output-format", "mp4",
                "--embed-metadata"
            });
            }
            else if (RbVideoOldTv?.IsChecked == true)
            {
                badge = $"{resLabel} OLD TV";
                args.AddRange(new[]
                {
                "-f", $"{videoFilter}+{langFilter}/best",
                "--recode-video", "mp4",
                "--postprocessor-args", "VideoConvertor:-r 30 -c:v libx264 -profile:v high -level:v 4.1 -pix_fmt yuv420p -crf 21 -c:a aac -b:a 192k"
            });
            }
            else if (RbVideoMp4?.IsChecked == true)
            {
                badge = $"{resLabel} MP4";
                args.AddRange(new[] { "-f", $"{videoFilter}+{langFilter}/best", "--merge-output-format", "mp4", "--embed-metadata" });
            }
            else
            {
                badge = $"{resLabel} MKV";
                args.AddRange(new[] { "-f", $"{videoFilter}+{langFilter}/best", "--merge-output-format", "mkv", "--embed-metadata" });
            }
            // Incorpora la miniatura come copertina del file video (escluso profilo Old TV)
            if (ChkPillEmbedThumb?.IsChecked == true && RbVideoOldTv?.IsChecked != true)
            {
                args.Add("--embed-thumbnail");
                args.Add("--convert-thumbnails");
                args.Add("jpg");
            }
        }

        // Sottotitoli reali/originali spuntati
        var selectedSubs = _subtitleItems
            .Where(s => s.IsChecked && !string.IsNullOrWhiteSpace(s.Code))
            .Select(s => s.Code.Trim())
            .Distinct()
            .ToList();

        if (selectedSubs.Count > 0)
        {
            args.Add("--write-subs");
            if (selectedSubs.Any(c => c.Contains("orig", StringComparison.OrdinalIgnoreCase)))
                args.Add("--write-auto-subs");
            args.Add("--sub-langs");
            args.Add(string.Join(",", selectedSubs));
            args.Add("--sub-format");
            args.Add("srt/vtt/best");
            args.Add("--ignore-errors");
            args.Add("--embed-subs");
        }

        if (ChkPillAria2?.IsChecked == true)
        {
            string ariaPath = Path.Combine(AppContext.BaseDirectory, "bin", "aria2c.exe");
            if (File.Exists(ariaPath))
            {
                args.Add("--downloader");
                args.Add(ariaPath);
                args.Add("--downloader-args");
                args.Add("aria2c:-x 16 -s 16 -k 1M");
            }
        }

        return (args, badge);
    }



    private async void BtnDownload_Click(object sender, RoutedEventArgs e)
    {
        var urls = _playlistItems.Count > 0
            ? _playlistItems.Select(x => x.Url).ToList()
            : TxtUrl.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(u => u.Trim())
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct()
                .ToList();

        bool isBatch = _playlistItems.Count > 0 ? false : (ChkBatchMode.IsChecked == true);

        if (urls.Count == 0)
        {
            ShowDarkAlert("Attenzione", "Inserisci almeno un URL valido prima di avviare il download.");
            return;

        }

        SaveUrlsToHistoryFile(urls);

        // Costruisce gli argomenti di yt-dlp dalla card selezionata (Video o Audio), pillola lingua e sottotitoli
        (List<string> dynamicArgs, string selectedBadge) = BuildArgumentsFromSelectedCards(isBatch);


        string binFolder = Path.Combine(AppContext.BaseDirectory, "bin");
        string ytDlpPath = Path.Combine(binFolder, "yt-dlp.exe");

        if (!File.Exists(ytDlpPath))
        {
            ShowDarkAlert("Eseguibile mancante", $"File non trovato:\n{ytDlpPath}\n\nPremi il tasto 'Binari' per scaricarlo automaticamente.", isError: true);
            return;

        }

        Directory.CreateDirectory(DownloadFolderPath);
        string outputTemplate = Path.Combine(DownloadFolderPath, "%(title)s.%(ext)s");

        _downloadCts = new CancellationTokenSource();
        BtnDownload.IsEnabled = false;
        BtnUpdate.IsEnabled = false;
        BtnDownloadBins.IsEnabled = false;
        ChkBatchMode.IsEnabled = false;
        BtnStop.IsEnabled = true;
        TxtLog.Clear();
        ResetSpeedGraph(true);

        try
        {
            for (int i = 0; i < urls.Count; i++)
            {
                _downloadCts.Token.ThrowIfCancellationRequested();

                string currentUrl = urls[i];
                AppendLog($"===========================================================");
                AppendLog($"[AL_DL] Download [{i + 1}/{urls.Count}] ({selectedBadge})");
                AppendLog($"[URL] {currentUrl}");
                AppendLog($"===========================================================");

                await RunYtDlpAsync(ytDlpPath, binFolder, dynamicArgs, outputTemplate, currentUrl, _downloadCts.Token);

                await AddToVisualHistoryAsync(currentUrl, selectedBadge);
            }

            AppendLog($"\n[AL_DL] Tutti i download ({urls.Count}/{urls.Count}) sono stati completati!");
        }
        catch (OperationCanceledException)
        {
            AppendLog("\n[AL_DL] Coda interrotta dall'utente.");
        }
        catch (Exception ex)
        {
            AppendLog($"\n[AL_DL - ERRORE] {ex.Message}");
        }
        finally
        {
            ResetSpeedGraph(false);
            BtnDownload.IsEnabled = true;
            BtnUpdate.IsEnabled = true;
            BtnDownloadBins.IsEnabled = true;
            ChkBatchMode.IsEnabled = true;
            BtnStop.IsEnabled = false;
            _downloadCts.Dispose();
            _downloadCts = null;
        }
    }





    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadCts is not null && !_downloadCts.IsCancellationRequested)
        {
            AppendLog("\n[AL_DL] Interruzione in corso...");
            BtnStop.IsEnabled = false;
            _downloadCts.Cancel();
        }
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(DownloadFolderPath);
            Process.Start(new ProcessStartInfo
            {
                FileName = DownloadFolderPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowDarkAlert("Errore Cartella", $"Impossibile aprire la cartella:\n{ex.Message}", isError: true);
        }
    }
    private void LoadSavedDownloadFolder()
    {
        try
        {
            if (File.Exists(_folderConfigPath))
            {
                string saved = File.ReadAllText(_folderConfigPath).Trim();
                if (!string.IsNullOrWhiteSpace(saved))
                    _customDownloadFolder = saved;
            }
        }
        catch { }

        if (TxtDownloadFolder != null)
            TxtDownloadFolder.Text = DownloadFolderPath;
        UpdateDiskSpaceInfo();
    }

    private void BtnBrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Seleziona la cartella di destinazione per i download",
            InitialDirectory = Directory.Exists(DownloadFolderPath)
                ? DownloadFolderPath
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _customDownloadFolder = dialog.FolderName;
            TxtDownloadFolder.Text = _customDownloadFolder;
            UpdateDiskSpaceInfo();
            try { File.WriteAllText(_folderConfigPath, _customDownloadFolder); } catch { }
            AppendLog($"[IMPOSTAZIONI] Nuova cartella di destinazione: {_customDownloadFolder}");
        }
    }
    private void UpdateDiskSpaceInfo()
    {
        if (LblDiskSpace == null) return;

        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(DownloadFolderPath)) ?? string.Empty;
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    double freeGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    double totalGb = drive.TotalSize / (1024.0 * 1024.0 * 1024.0);
                    string driveName = root.TrimEnd('\\');

                    LblDiskSpace.Text = $"Unità {driveName} • Spazio libero: {freeGb:F1} GB su {totalGb:F0} GB";

                    // Avvisa in rosso se restano meno di 5 GB liberi
                    string colorHex = freeGb < 5.0 ? "#FF6B6B" : "#FF0D90F4";
                    LblDiskSpace.Foreground = new System.Windows.Media.SolidColorBrush(
                        (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(colorHex));
                    return;
                }
            }
        }
        catch { }

        LblDiskSpace.Text = "Spazio libero su disco: non disponibile";
    }

    private void BtnResetFolder_Click(object sender, RoutedEventArgs e)
    {
        _customDownloadFolder = _defaultDownloadFolder;
        TxtDownloadFolder.Text = _defaultDownloadFolder;
        UpdateDiskSpaceInfo();
        try
        {
            if (File.Exists(_folderConfigPath))
                File.Delete(_folderConfigPath);
        }
        catch { }
        AppendLog($"[IMPOSTAZIONI] Cartella ripristinata a: {_defaultDownloadFolder}");
    }

    private async Task<bool> EnsureYtDlpExistsAsync()
    {
        string binFolder = Path.Combine(AppContext.BaseDirectory, "bin");
        string ytDlpPath = Path.Combine(binFolder, "yt-dlp.exe");

        if (File.Exists(ytDlpPath))
            return true;

        try
        {
            Directory.CreateDirectory(binFolder);
            AppendLog("[AL_DL] yt-dlp.exe non trovato nella cartella bin.");
            AppendLog("[AL_DL] Download automatico dell'ultima versione da GitHub in corso...");

            // Indirizzo costruito a pezzi per evitare alterazioni durante il copia-incolla
            string releaseUrl = "https://" + "github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";

            using var response = await _httpClient.GetAsync(releaseUrl, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            await using var netStream = await response.Content.ReadAsStreamAsync();
            await using var fileStream = new FileStream(ytDlpPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await netStream.CopyToAsync(fileStream);

            AppendLog("[AL_DL] yt-dlp.exe scaricato e installato correttamente!\n");
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"[AL_DL - ERRORE] Impossibile scaricare yt-dlp.exe: {ex.Message}");
            ShowDarkAlert("Errore", $"Impossibile scaricare yt-dlp.exe automaticamente:\n{ex.Message}", isError: true);
            return false;

        }
    }
    private void ShowDarkAlert(string title, string message, bool isError = false)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.SingleBorderWindow,
            Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1E1E20")),
            Foreground = System.Windows.Media.Brushes.White
        };

        var root = new StackPanel { Margin = new Thickness(18) };

        string accentHex = isError ? "#FF6B6B" : "#00D8FF";
        root.Children.Add(new TextBlock
        {
            Text = title,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(accentHex)),
            Margin = new Thickness(0, 0, 0, 10)
        });

        root.Children.Add(new TextBlock
        {
            Text = message,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 12,
            Foreground = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E0E0E0")),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 18)
        });

        var btnOk = new Button
        {
            Content = "OK",
            Width = 95,
            Height = 32,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#0E639C")),
            Foreground = System.Windows.Media.Brushes.White,
            BorderBrush = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1177BB")),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontWeight = FontWeights.Bold,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btnOk.Click += (_, _) => dlg.Close();

        root.Children.Add(btnOk);
        dlg.Content = root;
        dlg.ShowDialog();
    }

    private bool ShowDarkConfirm(string title, string message, string yesText = "Sì, continua", string noText = "Annulla")
    {
        bool confirmed = false;

        var dlg = new Window
        {
            Title = title,
            Width = 430,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.SingleBorderWindow,
            Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1E1E20")),
            Foreground = System.Windows.Media.Brushes.White
        };

        var root = new StackPanel { Margin = new Thickness(18) };

        root.Children.Add(new TextBlock
        {
            Text = title,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#00D8FF")),
            Margin = new Thickness(0, 0, 0, 10)
        });

        root.Children.Add(new TextBlock
        {
            Text = message,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 12,
            Foreground = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E0E0E0")),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 18)
        });

        var btnPanel = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var btnNo = new Button
        {
            Content = noText,
            Width = 95,
            Height = 32,
            Margin = new Thickness(0, 0, 8, 0),
            Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#2D2D30")),
            Foreground = System.Windows.Media.Brushes.White,
            BorderBrush = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#454545")),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btnNo.Click += (_, _) => { confirmed = false; dlg.Close(); };

        var btnYes = new Button
        {
            Content = yesText,
            Width = 120,
            Height = 32,
            Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#0E639C")),
            Foreground = System.Windows.Media.Brushes.White,
            BorderBrush = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1177BB")),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontWeight = FontWeights.Bold,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btnYes.Click += (_, _) => { confirmed = true; dlg.Close(); };

        btnPanel.Children.Add(btnNo);
        btnPanel.Children.Add(btnYes);
        root.Children.Add(btnPanel);

        dlg.Content = root;
        dlg.ShowDialog();

        return confirmed;
    }

    private async void BtnDownloadBins_Click(object sender, RoutedEventArgs e)
    {
        if (!ShowDarkConfirm(
            "Conferma Download Binari",
            "Vuoi scaricare e installare tutti i 7 eseguibili nella cartella bin?\n\n• yt-dlp.exe (Nightly)\n• ffmpeg.exe, ffplay.exe, ffprobe.exe\n• deno.exe, aria2c.exe, AtomicParsley.exe\n\nL'operazione scaricherà circa 250 MB. Continuare?"))
            return;


        string binFolder = Path.Combine(AppContext.BaseDirectory, "bin");
        Directory.CreateDirectory(binFolder);

        BtnDownload.IsEnabled = false;
        BtnUpdate.IsEnabled = false;
        BtnDownloadBins.IsEnabled = false;
        TxtLog.Clear();

        AppendLog("===========================================================");
        AppendLog("[AL_DL] Scaricamento completo dei 7 binari in corso...");
        AppendLog($"[DESTINAZIONE] {binFolder}");
        AppendLog("===========================================================");

        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");

        try
        {
            // 1. yt-dlp.exe
            AppendLog("\n[1/5] Scaricamento yt-dlp.exe...");
            byte[] ytdlpBytes = await http.GetByteArrayAsync("https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe");
            await File.WriteAllBytesAsync(Path.Combine(binFolder, "yt-dlp.exe"), ytdlpBytes);
            AppendLog("[OK] yt-dlp.exe installato.");

            // 2. FFmpeg suite (ffmpeg.exe, ffplay.exe, ffprobe.exe)
            AppendLog("\n[2/5] Scaricamento FFmpeg Essentials (ffmpeg, ffplay, ffprobe)...");
            await DownloadAndExtractExeFromZipAsync(
                http,
                "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip",
                binFolder,
                new[] { "ffmpeg.exe", "ffplay.exe", "ffprobe.exe" });

            // 3. deno.exe
            AppendLog("\n[3/5] Scaricamento deno.exe...");
            await DownloadAndExtractExeFromZipAsync(
                http,
                "https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip",
                binFolder,
                new[] { "deno.exe" });

            // 4. aria2c.exe
            AppendLog("\n[4/5] Scaricamento aria2c.exe...");
            await DownloadAndExtractExeFromZipAsync(
                http,
                "https://github.com/aria2/aria2/releases/download/release-1.37.0/aria2-1.37.0-win-32bit-build1.zip",
                binFolder,
                new[] { "aria2c.exe" });

            // 5. AtomicParsley.exe
            AppendLog("\n[5/5] Scaricamento AtomicParsley.exe...");
            await DownloadAndExtractExeFromZipAsync(
                http,
                "https://github.com/wez/atomicparsley/releases/latest/download/AtomicParsleyWindows.zip",
                binFolder,
                new[] { "AtomicParsley.exe" });

            AppendLog("\n===========================================================");
            AppendLog("[AL_DL] Tutti i 7 binari sono pronti nella cartella bin!");
            AppendLog("===========================================================");
        }
        catch (Exception ex)
        {
            AppendLog($"\n[ERRORE BINARI] {ex.Message}");
        }
        finally
        {
            BtnDownload.IsEnabled = true;
            BtnUpdate.IsEnabled = true;
            BtnDownloadBins.IsEnabled = true;
            UpdateDiskSpaceInfo();
        }
    }
    private void LoadWindowsVersionInfo()
    {
        if (LblWindowsVersion == null) return;

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key != null)
            {
                string productName = key.GetValue("ProductName")?.ToString() ?? "Windows";
                string displayVersion = key.GetValue("DisplayVersion")?.ToString() ?? string.Empty;
                string currentBuild = key.GetValue("CurrentBuildNumber")?.ToString() ?? string.Empty;
                object? ubr = key.GetValue("UBR");

                // Nei registri Windows 11 mantiene spesso "Windows 10" nel ProductName se build >= 22000
                if (int.TryParse(currentBuild, out int buildNum) && buildNum >= 22000)
                    productName = productName.Replace("Windows 10", "Windows 11");

                string fullBuild = ubr != null ? $"{currentBuild}.{ubr}" : currentBuild;
                string versionTag = !string.IsNullOrEmpty(displayVersion) ? $" {displayVersion}" : string.Empty;
                string arch = Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit";

                LblWindowsVersion.Text = $"{productName}{versionTag} ({arch} • Build {fullBuild})";
                return;
            }
        }
        catch { }

        LblWindowsVersion.Text = Environment.OSVersion.VersionString;
    }

    private async Task DownloadAndExtractExeFromZipAsync(System.Net.Http.HttpClient http, string zipUrl, string destFolder, string[] targetExeNames)
    {
        string tempZip = Path.Combine(Path.GetTempPath(), $"al_dl_{Guid.NewGuid():N}.zip");
        try
        {
            using (var response = await http.GetAsync(zipUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                await using var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None);
                await response.Content.CopyToAsync(fs);
            }

            using var archive = System.IO.Compression.ZipFile.OpenRead(tempZip);
            foreach (var entry in archive.Entries)
            {
                string fileName = Path.GetFileName(entry.FullName);
                if (targetExeNames.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                {
                    string destPath = Path.Combine(destFolder, fileName);
                    entry.ExtractToFile(destPath, overwrite: true);
                    AppendLog($"[OK] Estratto {fileName} ({entry.Length / (1024 * 1024)} MB)");
                }
            }
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    private async void BtnUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!ShowDarkConfirm(
            "Conferma Aggiornamento",
            "Vuoi verificare e scaricare l'aggiornamento di yt-dlp.exe (Nightly) e deno.exe?\n\nI file esistenti nella cartella bin verranno sovrascritti."))
            return;
        string binFolder = Path.Combine(AppContext.BaseDirectory, "bin");
        string ytDlpPath = Path.Combine(binFolder, "yt-dlp.exe");
        string denoPath = Path.Combine(binFolder, "deno.exe");

        BtnUpdate.IsEnabled = false;
        BtnDownload.IsEnabled = false;
        TxtLog.Clear();
        AppendLog("[AL_DL] Controllo aggiornamenti strumenti...\n--------------------------------------------------");

        try
        {
            bool existedBefore = File.Exists(ytDlpPath);

            // Se yt-dlp.exe manca lo scarica; se c'è già lo aggiorna
            if (await EnsureYtDlpExistsAsync())
            {
                if (existedBefore)
                {
                    AppendLog("[AL_DL] Aggiornamento yt-dlp.exe in corso...");
                    await RunToolCommandAsync(ytDlpPath, new List<string> { "-U" });
                }
            }

            if (File.Exists(denoPath))
            {
                AppendLog("\n[AL_DL] Aggiornamento deno.exe in corso...");
                await RunToolCommandAsync(denoPath, new List<string> { "upgrade" });
            }
            else
            {
                AppendLog($"\n[INFO] deno.exe non trovato in {binFolder} (passaggio saltato).");
            }

            AppendLog("\n[AL_DL] Controllo aggiornamenti terminato!");
        }
        catch (Exception ex)
        {
            AppendLog($"\n[AL_DL - ERRORE AGGIORNAMENTO] {ex.Message}");
        }
        finally
        {
            BtnUpdate.IsEnabled = true;
            BtnDownload.IsEnabled = true;
        }
    }


    private async Task RunToolCommandAsync(string exePath, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };

        process.OutputDataReceived += (_, e) => { if (e.Data is not null) AppendLog(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) AppendLog(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await process.WaitForExitAsync();
    }

    private async Task RunYtDlpAsync(string exePath, string binFolder, List<string> formatArgs, string outputTemplate, string url, CancellationToken token)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("--ffmpeg-location");
        psi.ArgumentList.Add(binFolder);
        psi.ArgumentList.Add("--newline");

        string denoPath = Path.Combine(binFolder, "deno.exe");
        if (File.Exists(denoPath))
        {
            psi.ArgumentList.Add("--js-runtimes");
            psi.ArgumentList.Add($"deno:{denoPath}");
        }

        foreach (var arg in formatArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        string targetUrl = url;
        string finalOutputTemplate = outputTemplate;

        if (!string.IsNullOrEmpty(_sniffedStreamUrl))
        {
            targetUrl = _sniffedStreamUrl;

            if (!string.IsNullOrEmpty(_sniffedReferer))
            {
                psi.ArgumentList.Add("--referer");
                psi.ArgumentList.Add(_sniffedReferer);
            }

            if (!string.IsNullOrEmpty(_sniffedUserAgent))
            {
                psi.ArgumentList.Add("--user-agent");
                psi.ArgumentList.Add(_sniffedUserAgent);
            }

            // psi.ArgumentList.Add("--hls-prefer-ffmpeg");

            // Usa il titolo della pagina web al posto di %(title)s (che per gli m3u8 sarebbe "master" o "index")
            string pageTitle = string.Empty;
            Dispatcher.Invoke(() => pageTitle = TxtVideoTitle.Text.Replace("🌐", "").Trim());

            if (!string.IsNullOrWhiteSpace(pageTitle) &&
                !pageTitle.StartsWith("Copia un link", StringComparison.OrdinalIgnoreCase) &&
                !pageTitle.StartsWith("Ricerca flusso", StringComparison.OrdinalIgnoreCase))
            {
                foreach (char c in Path.GetInvalidFileNameChars())
                    pageTitle = pageTitle.Replace(c, '_');

                if (pageTitle.Length > 100)
                    pageTitle = pageTitle.Substring(0, 100).Trim();

                string folder = Path.GetDirectoryName(outputTemplate) ?? DownloadFolderPath;
                finalOutputTemplate = Path.Combine(folder, $"{pageTitle}.%(ext)s");
            }
        }

        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(finalOutputTemplate);
        psi.ArgumentList.Add(targetUrl);

        using var process = new Process { StartInfo = psi };

        bool ffmpegNotified = false;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;

            UpdateSpeedGraphFromLog(e.Data);

            if (!ffmpegNotified &&
                (e.Data.StartsWith("[Merger]") ||
                 e.Data.StartsWith("[ExtractAudio]") ||
                 e.Data.StartsWith("[VideoConvertor]") ||
                 e.Data.StartsWith("[Fixup")))
            {
                ffmpegNotified = true;
                Dispatcher.Invoke(() =>
                {
                    LblProgressPercent.Text = "FFmpeg...";
                    DownloadProgressBar.BeginAnimation(ProgressBar.ValueProperty, null);
                    DownloadProgressBar.IsIndeterminate = true;
                });
                AppendLog("==================================================");
                AppendLog("[FFMPEG] Elaborazione e conversione file in corso, attendere...");
                AppendLog("==================================================");
            }

            AppendLog(e.Data);
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            UpdateSpeedGraphFromLog(e.Data);
            AppendLog($"[INFO/ERR] {e.Data}");
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var registration = token.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        });

        await process.WaitForExitAsync(token);
    }





    public class HistoryItem
    {
        public string Url { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string ChannelName { get; set; } = string.Empty;   // <-- NUOVO
        public string ViewCountText { get; set; } = string.Empty; // <-- NUOVO
        public string FilePath { get; set; } = string.Empty;
        public string QualityBadge { get; set; } = "1080P";
        public string Duration { get; set; } = "00:00";
        public string ThumbnailPath { get; set; } = string.Empty;
        public DateTime DownloadedAt { get; set; } = DateTime.Now;

        [System.Text.Json.Serialization.JsonIgnore]
        public string SubtitleInfo => string.Join(" • ",
            new[] { ChannelName, ViewCountText }.Where(s => !string.IsNullOrWhiteSpace(s)));
        public bool FileExists => !string.IsNullOrEmpty(FilePath) && File.Exists(FilePath);

        [System.Text.Json.Serialization.JsonIgnore]
        public System.Windows.Media.ImageSource? ThumbnailImage
        {
            get
            {
                if (string.IsNullOrEmpty(ThumbnailPath) || !File.Exists(ThumbnailPath)) return null;
                try
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(ThumbnailPath, UriKind.Absolute);
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
                catch { return null; }
            }
        }
    }
    private readonly ObservableCollection<HistoryItem> _historyItems = new();
    private readonly string _historyJsonPath = Path.Combine(AppContext.BaseDirectory, "cronologia.json");
    private readonly string _historyThumbsDir = Path.Combine(AppContext.BaseDirectory, "history_thumbs");

    // Nel costruttore MainWindow(), dopo InitializeComponent():
    // LstHistory.ItemsSource = _historyItems;
    // LoadHistoryFromDisk();

    private void LoadHistoryFromDisk()
    {
        try
        {
            if (!File.Exists(_historyJsonPath)) return;
            string json = File.ReadAllText(_historyJsonPath);
            var list = System.Text.Json.JsonSerializer.Deserialize<List<HistoryItem>>(json);
            if (list == null) return;

            _historyItems.Clear();
            foreach (var item in list)
                _historyItems.Add(item);

            TabHistory.Header = $"Cronologia ({_historyItems.Count})";
            RefreshDownloadActivityHeatmap();
        }
        catch { }
    }

    private void SaveHistoryToDisk()
    {
        try
        {
            var opts = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(_historyJsonPath, System.Text.Json.JsonSerializer.Serialize(_historyItems, opts));
            TabHistory.Header = $"Cronologia ({_historyItems.Count})";
            RefreshDownloadActivityHeatmap();
        }
        catch { }
    }

    private async Task AddToVisualHistoryAsync(string url, string formatTag)
    {
        try
        {
            Directory.CreateDirectory(_historyThumbsDir);

            string ytDlpPath = Path.Combine(AppContext.BaseDirectory, "bin", "yt-dlp.exe");
            var psi = new ProcessStartInfo
            {
                FileName = ytDlpPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--dump-single-json");
            psi.ArgumentList.Add("--skip-download");
            psi.ArgumentList.Add("--no-warnings");

            // Aggiunge cookie e deno come nell'anteprima per evitare blocchi di YouTube
            string browserCookie = (CmbBrowserCookies?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "none";
            if (!string.IsNullOrEmpty(browserCookie) && browserCookie != "none")
            {
                psi.ArgumentList.Add("--cookies-from-browser");
                psi.ArgumentList.Add(browserCookie);
            }
            string denoPath = Path.Combine(AppContext.BaseDirectory, "bin", "deno.exe");
            if (File.Exists(denoPath))
            {
                psi.ArgumentList.Add("--js-runtimes");
                psi.ArgumentList.Add($"deno:{denoPath}");
            }

            psi.ArgumentList.Add(url);

            using var proc = Process.Start(psi);
            if (proc == null) return;
            string json = await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();

            string title = !string.IsNullOrWhiteSpace(TxtVideoTitle?.Text) && TxtVideoTitle.Text != "Titolo sconosciuto"
                ? TxtVideoTitle.Text
                : url;
            string channel = string.Empty;
            string views = string.Empty;
            string duration = !string.IsNullOrWhiteSpace(TxtDuration?.Text) ? TxtDuration.Text : "00:00";
            string thumbUrl = string.Empty;

            if (!string.IsNullOrWhiteSpace(json))
            {
                string firstLine = json.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                       .FirstOrDefault(l => l.TrimStart().StartsWith("{")) ?? json;
                using var doc = System.Text.Json.JsonDocument.Parse(firstLine);
                var root = doc.RootElement;

                if (root.TryGetProperty("title", out var t) && !string.IsNullOrWhiteSpace(t.GetString()))
                    title = t.GetString()!;

                channel = ExtractChannelFromJson(root);
                views = FormatViewsFromJson(root);
                duration = FormatDurationFromJson(root);
                thumbUrl = ExtractThumbnailFromJson(root);
            }

            string badge = formatTag switch
            {
                "max_mkv" => "MAX MKV",
                "1080_max_mp4" or "1080_mkv_max" or "1080_old_tv" => "1080P",
                "mp3_192" or "mp3" => "MP3",
                "m4a" => "M4A",
                "mp4_noaudio" => "NO AUDIO",
                _ => string.IsNullOrWhiteSpace(formatTag) ? "VIDEO" : formatTag
            };

            string downloadedFile = Directory.Exists(DownloadFolderPath)
                ? (Directory.GetFiles(DownloadFolderPath)
                    .Where(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                                !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) &&
                                !f.EndsWith(".temp", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault() ?? DownloadFolderPath)
                : DownloadFolderPath;

            // 1. Recupera i byte della miniatura (usa la cache solo se non siamo in modalità playlist/batch)
            byte[]? imgBytes = _playlistItems.Count == 0 ? _currentOriginalThumbBytes : null;

            if (imgBytes == null || imgBytes.Length <= 2000)
            {
                string? ytId = ExtractYouTubeVideoId(url);
                if (!string.IsNullOrEmpty(ytId))
                {
                    foreach (var res in new[] { "maxresdefault.jpg", "hqdefault.jpg" })
                    {
                        try
                        {
                            var bytes = await _httpClient.GetByteArrayAsync($"https://ytimg.com/vi/{ytId}/{res}");
                            if (bytes != null && bytes.Length > 2000)
                            {
                                imgBytes = bytes;
                                break;
                            }
                        }
                        catch { }
                    }
                }
            }

            if ((imgBytes == null || imgBytes.Length <= 2000) && !string.IsNullOrEmpty(thumbUrl))
            {
                try
                {
                    imgBytes = await _httpClient.GetByteArrayAsync(thumbUrl);
                }
                catch { }
            }

            // 2. Converte e salva sempre in PNG reale in history_thumbs
            string savedThumbPath = string.Empty;
            if (imgBytes != null && imgBytes.Length > 0)
            {
                try
                {
                    using var magick = new ImageMagick.MagickImage(imgBytes);
                    magick.Format = ImageMagick.MagickFormat.Png;
                    savedThumbPath = Path.Combine(_historyThumbsDir, $"{Guid.NewGuid():N}.png");
                    await magick.WriteAsync(savedThumbPath);
                }
                catch (Exception ex)
                {
                    AppendLog($"[ERRORE MINIATURA CRONOLOGIA] {ex.Message}");
                }
            }

            _historyItems.Insert(0, new HistoryItem
            {
                Url = url,
                Title = title,
                ChannelName = channel,
                ViewCountText = views,
                FilePath = downloadedFile,
                QualityBadge = badge,
                Duration = duration,
                ThumbnailPath = savedThumbPath,
                DownloadedAt = DateTime.Now
            });

            SaveHistoryToDisk();
            RefreshDownloadActivityHeatmap();
            AppendLog($"[CRONOLOGIA] Salvato: {title}");
        }
        catch (Exception ex)
        {
            AppendLog($"[ERRORE CRONOLOGIA] {ex.Message}");
        }
    }



    private readonly List<double> _speedHistory = new();
    private double _peakSpeedMBs = 0;
    private static readonly System.Text.RegularExpressions.Regex _percentRegex =
    new(@"\[download\]\s+([0-9]+(?:\.[0-9]+)?)%", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex _speedRegex =
        new(@"at\s+([0-9]+(?:\.[0-9]+)?)\s*(KiB|MiB|GiB|KB|MB|GB)/s", System.Text.RegularExpressions.RegexOptions.Compiled);

    private void ResetSpeedGraph(bool show)
    {
        Dispatcher.Invoke(() =>
        {
            _speedHistory.Clear();
            _peakSpeedMBs = 0;
            SpeedLinePolyline.Points.Clear();
            SpeedFillPolygon.Points.Clear();
            LblCurrentSpeed.Text = "Velocità: 0.00 MB/s";
            LblPeakSpeed.Text = "Picco: 0.00 MB/s";

            // Reset barra animata
            LblProgressPercent.Text = "0%";
            DownloadProgressBar.BeginAnimation(ProgressBar.ValueProperty, null);
            DownloadProgressBar.Value = 0;
            DownloadProgressBar.IsIndeterminate = show; // Parte animata finché non arrivano i dati

            PanelSpeedGraph.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    private void UpdateSpeedGraphFromLog(string line)
    {
        // 1. AGGIORNA PERCENTUALE BARRA ANIMATA
        var pctMatch = _percentRegex.Match(line);
        if (pctMatch.Success && double.TryParse(pctMatch.Groups[1].Value,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double pct))
        {
            Dispatcher.Invoke(() =>
            {
                if (DownloadProgressBar.IsIndeterminate)
                    DownloadProgressBar.IsIndeterminate = false;

                LblProgressPercent.Text = $"{pct:F1}%";

                var anim = new System.Windows.Media.Animation.DoubleAnimation
                {
                    To = pct,
                    Duration = TimeSpan.FromMilliseconds(220),
                    EasingFunction = new System.Windows.Media.Animation.QuadraticEase
                    {
                        EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                    }
                };
                DownloadProgressBar.BeginAnimation(ProgressBar.ValueProperty, anim);
            });
        }

        // 2. AGGIORNA GRAFICO VELOCITÀ
        var match = _speedRegex.Match(line);
        if (!match.Success) return;

        var groups = match.Groups.Cast<System.Text.RegularExpressions.Group>().ToList();
        if (!double.TryParse(groups.ElementAt(1).Value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double val))
            return;

        string unit = groups.ElementAt(2).Value;
        double speedMBs = unit switch
        {
            "KiB" or "KB" => val / 1024.0,
            "GiB" or "GB" => val * 1024.0,
            _ => val
        };

        Dispatcher.Invoke(() =>
        {
            _speedHistory.Add(speedMBs);
            if (_speedHistory.Count > 60)
                _speedHistory.RemoveAt(0);

            if (speedMBs > _peakSpeedMBs)
                _peakSpeedMBs = speedMBs;

            LblCurrentSpeed.Text = $"Velocità: {speedMBs:F2} MB/s";
            LblPeakSpeed.Text = $"Picco: {_peakSpeedMBs:F2} MB/s";

            double w = PanelSpeedGraph.ActualWidth;
            double h = PanelSpeedGraph.ActualHeight - 12; // Lascia spazio per la barra in basso
            if (w <= 0 || h <= 0 || _speedHistory.Count < 2) return;

            double maxScale = Math.Max(_peakSpeedMBs * 1.15, 1.0);
            double stepX = w / 59.0;

            var linePoints = new System.Windows.Media.PointCollection();
            var fillPoints = new System.Windows.Media.PointCollection();

            double startX = w - ((_speedHistory.Count - 1) * stepX);
            fillPoints.Add(new Point(startX, h));

            for (int i = 0; i < _speedHistory.Count; i++)
            {
                double x = startX + (i * stepX);
                double y = h - ((_speedHistory[i] / maxScale) * (h - 18)) - 4;
                var pt = new Point(x, y);
                linePoints.Add(pt);
                fillPoints.Add(pt);
            }

            fillPoints.Add(new Point(w, h));

            SpeedLinePolyline.Points = linePoints;
            SpeedFillPolygon.Points = fillPoints;
        });
    }



    private void BtnReloadHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not HistoryItem item || string.IsNullOrWhiteSpace(item.Url))
            return;

        if (ChkBatchMode.IsChecked == true)
        {
            if (!TxtUrl.Text.Contains(item.Url, StringComparison.OrdinalIgnoreCase))
            {
                TxtUrl.Text = string.IsNullOrWhiteSpace(TxtUrl.Text)
                    ? item.Url
                    : TxtUrl.Text.TrimEnd() + Environment.NewLine + item.Url;
            }
        }
        else
        {
            TxtUrl.Text = item.Url;
        }

        MainTabControl.SelectedIndex = 0; // Passa subito alla scheda Downloader
    }

    private void TxtSearchHistory_TextChanged(object sender, TextChangedEventArgs e)
    {
        string q = TxtSearchHistory.Text.Trim();
        if (string.IsNullOrEmpty(q))
        {
            LstHistory.ItemsSource = _historyItems;
            return;
        }

        LstHistory.ItemsSource = _historyItems
            .Where(x => x.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        x.FilePath.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
    private void HistoryThumbnail_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el && el.DataContext is HistoryItem item && !string.IsNullOrWhiteSpace(item.Url))
        {
            if (Uri.TryCreate(item.Url, UriKind.Absolute, out _))
            {
                Process.Start(new ProcessStartInfo(item.Url) { UseShellExecute = true });
            }
        }
    }
    private void BtnPlayHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is HistoryItem item && File.Exists(item.FilePath))
            Process.Start(new ProcessStartInfo(item.FilePath) { UseShellExecute = true });
    }

    private void BtnFolderHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is HistoryItem item)
        {
            if (File.Exists(item.FilePath))
                Process.Start("explorer.exe", $"/select,\"{item.FilePath}\"");
            else if (Directory.Exists(DownloadFolderPath))
                Process.Start("explorer.exe", DownloadFolderPath);
        }
    }

    private void BtnDeleteHistoryItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is HistoryItem item)
        {
            try { if (File.Exists(item.ThumbnailPath)) File.Delete(item.ThumbnailPath); } catch { }
            _historyItems.Remove(item);
            SaveHistoryToDisk();
        }
    }

    private void BtnClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (!ShowDarkConfirm("Pulisci Cronologia", "Vuoi eliminare tutta la cronologia visiva?", "Sì, elimina", "Annulla"))
            return;


        foreach (var item in _historyItems)
        {
            try { if (File.Exists(item.ThumbnailPath)) File.Delete(item.ThumbnailPath); } catch { }
        }
        _historyItems.Clear();
        SaveHistoryToDisk();
    }


    private void AppendLog(string text)
    {
        Dispatcher.InvokeAsync(() =>
        {
            TxtLog.AppendText(text + Environment.NewLine);
            TxtLog.ScrollToEnd();
        });

    }
    public class VideoFormatCard
    {
        public string ResolutionLabel { get; set; } = "1080P"; // es. 4K, 2K, 1080P, 720P
        public string SizeText { get; set; } = "~ MB";         // es. 1.14 GB
        public string FpsText { get; set; } = "30 fps";
        public string CodecText { get; set; } = "avc1";
        public string FormatFilter { get; set; } = string.Empty;
        public bool IsBest { get; set; }
        public bool IsHdr { get; set; }
        public bool IsSelected { get; set; }
    }

    public class AudioFormatCard
    {
        public string BitrateLabel { get; set; } = "128kbps";
        public string SizeText { get; set; } = "~ MB";
        public string CodecText { get; set; } = "opus";
        public string FormatId { get; set; } = string.Empty;
        public bool IsSelected { get; set; }
    }

    public class SubtitleLangItem
    {
        public string Code { get; set; } = "it";
        public string DisplayName { get; set; } = "Italian";
        public bool IsChecked { get; set; }
    }

}
