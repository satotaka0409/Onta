using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Onta.View.Core;
using Onta.View.Language;

namespace Onta.View.Manual;

/// <summary>
/// マニュアルフォルダーの Markdown を章一覧に並べ、選択した章を整形して表示するパネルです。
/// </summary>
public partial class ManualPanel : UserControl
{
    private const string IndexFileName = "00_index.md";
    private const string ReadmeFileName = "README.md";
    private const string LicenseFileName = "99_licence.md";

    private readonly ObservableCollection<ManualChapter> _chapters = [];

    /// <summary>本文のリンクで文書を開く前に表示していた文書（「戻る」で戻る先。章を選び直したら消す）です。</summary>
    private readonly Stack<string> _backStack = new();

    /// <summary>本文に表示中の文書のパスです。</summary>
    private string? _shownPath;
    private bool _initialized;

    /// <summary>
    /// パネルを初期化し、初回表示時に章一覧を読み込みます。
    /// </summary>
    public ManualPanel()
    {
        InitializeComponent();
        ChapterList.ItemsSource = _chapters;
        Loaded += (_, _) =>
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;
            ReloadChapters();
        };
    }

    /// <summary>
    /// マニュアルフォルダーを走査して章一覧を作り直し、選択中の章（無ければ先頭）を再表示します。
    /// </summary>
    public void ReloadChapters()
    {
        var selectedPath = (ChapterList.SelectedItem as ManualChapter)?.FilePath;
        _backStack.Clear();
        _shownPath = null;
        BackButton.IsEnabled = false;
        _chapters.Clear();

        var manualDir = AppPaths.ManualDir;
        if (!Directory.Exists(manualDir))
        {
            StatusText.Text = CoreViewText.ManualFolderNotFound(manualDir);
            DocumentViewer.Document = CreateRenderer(manualDir).RenderMessage(CoreViewText.ManualNotFound);
            return;
        }

        // README.md はリポジトリ閲覧用の目次なので、アプリでは 00_index.md を目次として使う
        var files = Directory.GetFiles(manualDir, "*.md")
            .Where(path => !string.Equals(Path.GetFileName(path), ReadmeFileName, StringComparison.OrdinalIgnoreCase))
            .Where(path => !string.Equals(Path.GetFileName(path), LicenseFileName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => IsIndexFile(path) ? 0 : 1)
            .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        foreach (var path in files)
        {
            _chapters.Add(new ManualChapter(path, ReadTitle(path)));
        }

        // 仕様書（specification\*.mdc）は章一覧に並べず、「10. データ構造」のリンクから本文に開く
        // ライセンスは言語フォルダーの外（Onta_manual 直下）に 1 つだけ置く。言語フォルダーにあればそちらを使う
        var licensePath = new[] { manualDir, Path.GetDirectoryName(manualDir) }
            .Where(dir => !string.IsNullOrEmpty(dir))
            .Select(dir => Path.Combine(dir!, LicenseFileName))
            .FirstOrDefault(File.Exists);
        if (licensePath is not null)
        {
            _chapters.Add(new ManualChapter(licensePath, CoreViewText.ManualLicenseTitle));
        }

        StatusText.Text = manualDir;
        var target = _chapters.FirstOrDefault(chapter => PathEquals(chapter.FilePath, selectedPath))
            ?? _chapters.FirstOrDefault();
        if (target is null)
        {
            DocumentViewer.Document = CreateRenderer(manualDir).RenderMessage(CoreViewText.ManualNoChapters);
            return;
        }

        ChapterList.SelectedItem = target;
        ChapterList.ScrollIntoView(target);
    }

    /// <summary>
    /// 「再読込」押下で章一覧と本文を読み直します。
    /// </summary>
    /// <param name="sender">イベント送信元。</param>
    /// <param name="e">ルーティングイベント引数。</param>
    private void OnReloadClick(object sender, RoutedEventArgs e)
    {
        // リンクで開いた文書を表示中なら、読み直した後もその文書と「戻る」先を残す
        var linkedPath = _backStack.Count > 0 ? _shownPath : null;
        var backPaths = _backStack.Reverse().ToArray();
        ReloadChapters();
        if (linkedPath is null || !File.Exists(linkedPath))
        {
            return;
        }

        foreach (var path in backPaths)
        {
            _backStack.Push(path);
        }

        ShowDocument(linkedPath);
    }

    /// <summary>
    /// 「戻る」押下で、本文のリンクで開く前の文書を表示します。
    /// </summary>
    /// <param name="sender">イベント送信元。</param>
    /// <param name="e">ルーティングイベント引数。</param>
    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        if (_backStack.Count > 0)
        {
            ShowDocument(_backStack.Pop());
        }
    }

    /// <summary>
    /// 章の選択が変わったら、「戻る」先を消してその章の Markdown を表示します。
    /// </summary>
    /// <param name="sender">イベント送信元。</param>
    /// <param name="e">選択変更のイベント引数。</param>
    private void OnChapterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChapterList.SelectedItem is ManualChapter chapter)
        {
            _backStack.Clear();
            ShowDocument(chapter.FilePath);
        }
    }

    /// <summary>
    /// 文書（章・仕様書）を読み込み、FlowDocument に整形して表示します。
    /// </summary>
    /// <param name="path">表示する Markdown（.md / .mdc）のパス。</param>
    private void ShowDocument(string path)
    {
        _shownPath = path;
        BackButton.IsEnabled = _backStack.Count > 0;
        var directory = Path.GetDirectoryName(path) ?? string.Empty;
        var renderer = CreateRenderer(directory);
        try
        {
            DocumentViewer.Document = renderer.Render(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DocumentViewer.Document = renderer.RenderMessage(CoreViewText.ManualLoadFailed(ex.Message));
        }
    }

    /// <summary>
    /// 指定フォルダーを基準にリンク・画像を解決するレンダラーを作成します。
    /// </summary>
    /// <param name="baseDirectory">相対リンクと画像の基準フォルダー。</param>
    /// <returns>リンククリックをこのパネルへ渡すレンダラー。</returns>
    private MarkdownFlowDocumentRenderer CreateRenderer(string baseDirectory)
    {
        return new MarkdownFlowDocumentRenderer(baseDirectory, url => OnLinkClicked(baseDirectory, url));
    }

    /// <summary>
    /// 本文中のリンクを処理します。章一覧にある章は章を切り替え、それ以外の Markdown（仕様書 .mdc など）は本文に開いて「戻る」で戻れるようにし、
    /// http(s) やその他のファイルは既定のアプリで開きます。
    /// </summary>
    /// <param name="baseDirectory">表示中の章のフォルダー。</param>
    /// <param name="url">Markdown 上のリンク先。</param>
    private void OnLinkClicked(string baseDirectory, string url)
    {
        if (ManualLinkResolver.IsExternal(url))
        {
            OpenWithShell(url);
            return;
        }

        if (ManualLinkResolver.IsAnchorOnly(url))
        {
            return;
        }

        if (!ManualLinkResolver.TryGetFullPath(baseDirectory, url, out var fullPath))
        {
            StatusText.Text = CoreViewText.ManualLinkUnresolved(url);
            return;
        }

        var chapter = _chapters.FirstOrDefault(item => PathEquals(item.FilePath, fullPath));
        if (chapter is not null && !ReferenceEquals(chapter, ChapterList.SelectedItem))
        {
            ChapterList.SelectedItem = chapter;
            ChapterList.ScrollIntoView(chapter);
            return;
        }

        var existing = ManualLinkResolver.ResolveExistingFile(
            fullPath,
            AppPaths.ManualDir,
            Path.Combine(AppContext.BaseDirectory, "manual"));
        if (existing is not null && ManualLinkResolver.IsManualDocument(existing))
        {
            if (_shownPath is not null && !PathEquals(_shownPath, existing))
            {
                _backStack.Push(_shownPath);
            }

            ShowDocument(existing);
            return;
        }

        if (existing is not null)
        {
            OpenWithShell(existing);
            return;
        }

        StatusText.Text = CoreViewText.ManualLinkNotFound(url);
    }

    /// <summary>
    /// URL またはファイルを OS の既定アプリで開きます。
    /// </summary>
    /// <param name="target">開く URL またはファイルパス。</param>
    private void OpenWithShell(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StatusText.Text = CoreViewText.ManualOpenFailed(ex.Message);
        }
    }

    /// <summary>
    /// 章ファイルの最初の H1 見出しを表示名として読み取ります。無ければファイル名を使います。
    /// </summary>
    /// <param name="path">章ファイルのパス。</param>
    /// <returns>最初の H1 見出し。無ければ拡張子を除いたファイル名。</returns>
    private static string ReadTitle(string path)
    {
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("# ", StringComparison.Ordinal))
                {
                    return trimmed[2..].Trim();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return Path.GetFileNameWithoutExtension(path);
    }

    /// <summary>
    /// 目次ファイル（00_index.md）かどうかを判定します。
    /// </summary>
    /// <param name="path">判定するファイルパス。</param>
    /// <returns>ファイル名が 00_index.md なら true。</returns>
    private static bool IsIndexFile(string path)
    {
        return string.Equals(Path.GetFileName(path), IndexFileName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 2 つのパスが同じファイルを指すかを大文字小文字を区別せずに比較します。
    /// </summary>
    /// <param name="left">比較するパス。</param>
    /// <param name="right">比較するもう一方のパス。</param>
    /// <returns>フルパスが一致すれば true。</returns>
    private static bool PathEquals(string left, string? right)
    {
        return right is not null
            && string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// マニュアルの 1 章（Markdown ファイル）です。
/// </summary>
/// <param name="FilePath">Markdown ファイルの絶対パス。</param>
/// <param name="Title">章一覧に表示する名前（最初の H1 見出し）。</param>
public sealed record ManualChapter(string FilePath, string Title);
