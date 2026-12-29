using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TocExtractor.App;
using TocExtractor.App.Pipeline;
using TocExtractor.App.Scanning;
using TocExtractor.App.Session;
using TocExtractor.Core.Fetching;
using TocExtractor.Core.Models;
using TocExtractor.Desktop.Services;

namespace TocExtractor.Desktop.ViewModels;

/// <summary>Which tab of the right-hand side is showing.</summary>
public enum Tab
{
    Chapters,
    Reader,
    Activity,
}

/// <summary>Where an extraction is.</summary>
public enum Stage
{
    Idle,
    Scanning,
    SigningIn,
    Saving,
    Stopping,
}

/// <summary>
/// One extraction: paste a novel's page, scan it, choose a range, save it as
/// TXT or PDF. Any number run at once, each in its own entry on the left.
/// </summary>
/// <remarks>
/// All state changes happen on the UI thread. The session reports from
/// thread-pool threads, so those reports go through <c>post</c>, which is the
/// dispatcher in the app and a direct call in tests. Every step is also
/// written to this extraction's CSV log as it happens, so a crash or a
/// failure can be looked into afterwards.
/// </remarks>
public sealed partial class JobViewModel : ObservableObject, IAsyncDisposable
{
    private static readonly HashSet<string> RailInputs =
    [
        nameof(Stage), nameof(Status), nameof(Problem), nameof(PersonMessage), nameof(Scan), nameof(NovelUrl),
        nameof(ProgressPercent), nameof(ProgressLine), nameof(SavedCount), nameof(HasOutput), nameof(PaceNote),
        nameof(PlanSummary),
    ];

    private readonly INovelService session;
    private readonly MainViewModel owner;
    private readonly Action<Action> post;
    private readonly Dictionary<int, ChapterRow> rowsByNumber = [];
    private CancellationTokenSource? running;
    private RangePreview? preview;
    private ChromeBook? imported;
    private bool slowConfirmed;
    private CsvLog? log;
    private bool closed;
    private string? savedFolder;

    /// <summary>The book the chosen range belongs to, so a scan of another book starts from its whole range.</summary>
    private string? rangeBook;

    internal JobViewModel(int number, INovelService session, MainViewModel owner, Action<Action> post)
    {
        this.Number = number;
        this.session = session;
        this.owner = owner;
        this.post = post;
        this.session.PersonNeeded += this.OnPersonNeeded;
        this.session.PaceNote += this.OnPaceNote;
    }

    /// <summary>
    /// Why this extraction is going slower than usual, while it saves, so a
    /// long gap between chapters is never mistaken for the app hanging.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPaceNote))]
    public partial string? PaceNote { get; set; }

    public bool HasPaceNote => this.PaceNote is not null && this.Stage == Stage.Saving;

    private void OnPaceNote(object? sender, string? note) => this.post(() =>
    {
        this.PaceNote = note;
        this.OnPropertyChanged(nameof(this.HasPaceNote));
    });

    /// <summary>This extraction's number in the list, from 1, never reused while the app is open.</summary>
    public int Number { get; }

    // -- the form -----------------------------------------------------------

    [ObservableProperty]
    public partial string NovelUrl { get; set; } = "";

    [ObservableProperty]
    public partial decimal? From { get; set; }

    [ObservableProperty]
    public partial decimal? To { get; set; }

    [ObservableProperty]
    public partial bool Text { get; set; } = true;

    [ObservableProperty]
    public partial bool Pdf { get; set; }

    [ObservableProperty]
    public partial string OutputDirectory { get; set; } = AppPaths.DefaultOutputDirectory;

    [ObservableProperty]
    public partial bool StartOver { get; set; }

    // -- status ---------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusShown))]
    public partial string Status { get; set; } = "";

    /// <summary>
    /// The status as shown above the tabs, without the count the progress
    /// line under it already gives: "Done. 9 of 9 saved." reads "Done.". On
    /// the other tabs that line is hidden, so the count stays.
    /// </summary>
    public string StatusShown
    {
        get
        {
            if (this.Chapters.Count == 0 || !this.ShowChapters)
            {
                return this.Status;
            }

            // Whole numbers only: "0 of 10 saved" is not the count in "10 of 10 saved".
            var repeated = new Regex(@"(?<![\d,])" + Regex.Escape(this.ProgressLine) + @"(?![\d,])\.?\s*", RegexOptions.CultureInvariant);
            return repeated.Replace(this.Status, "", 1).Trim();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    public partial string? Problem { get; set; }

    public bool HasProblem => this.Problem is not null;

    /// <summary>What the person must do in the browser right now, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PersonNeeded))]
    public partial string? PersonMessage { get; set; }

    public bool PersonNeeded => this.PersonMessage is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(FormLocked), nameof(IsSigningIn), nameof(Step), nameof(IsStep1),
        nameof(IsStep2), nameof(IsStep3), nameof(Step1Done), nameof(Step2Done))]
    public partial Stage Stage { get; set; }

    /// <summary>Scanning, saving or stopping: the extraction cannot be closed.</summary>
    public bool IsBusy => this.Stage is Stage.Scanning or Stage.Saving or Stage.Stopping;

    public bool FormLocked => this.Stage != Stage.Idle;

    public bool IsSigningIn => this.Stage == Stage.SigningIn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChapters), nameof(ShowReader), nameof(ShowActivity), nameof(StatusShown))]
    public partial Tab CurrentTab { get; set; } = Tab.Chapters;

    public bool ShowChapters => this.CurrentTab == Tab.Chapters;

    public bool ShowReader => this.CurrentTab == Tab.Reader;

    public bool ShowActivity => this.CurrentTab == Tab.Activity;

    // -- the entry on the left ------------------------------------------------

    /// <summary>The book's title once scanned, else the site, else a placeholder.</summary>
    public string Caption =>
        !string.IsNullOrWhiteSpace(this.Scan?.BookTitle)
            ? FirstLine(this.Scan.BookTitle)
            : Uri.TryCreate(this.NovelUrl.Trim(), UriKind.Absolute, out var uri) && uri.Host.Length > 0
                ? uri.Host
                : string.Create(CultureInfo.InvariantCulture, $"New extraction {this.Number}");

    /// <summary>One short line on where this extraction is, for the list on the left.</summary>
    public string RailStatus => this.Stage switch
    {
        Stage.Scanning => "Scanning...",
        Stage.SigningIn => "Signing in",
        Stage.Stopping => "Stopping...",
        Stage.Saving when this.PersonNeeded => "Needs you in the browser",
        Stage.Saving when this.PaceNote is not null => string.Create(CultureInfo.InvariantCulture, $"Saving, {this.SavedCount} of {this.Chapters.Count}, slower on purpose"),
        Stage.Saving => string.Create(CultureInfo.InvariantCulture, $"Saving, {this.SavedCount} of {this.Chapters.Count}"),
        _ when this.Problem is not null => "Needs attention",
        _ when this.Status.StartsWith("Done.", StringComparison.Ordinal) => string.Create(
            CultureInfo.InvariantCulture, $"Done, {this.SavedCount} of {this.Chapters.Count}"),
        _ when this.Status.StartsWith("Stopped.", StringComparison.Ordinal) => "Stopped",
        _ when this.Chapters.Count > 0 => this.ProgressLine,

        // Not "Ready to save" when Save cannot be pressed: a range outside
        // the book said so here, and the extraction looked stuck.
        _ when this.ScanReady && this.preview?.Plan.Problem is { } problem => this.OutOfBook
            ? string.Create(CultureInfo.InvariantCulture, $"Only chapters {this.FirstChapter:0} to {this.LastChapter:0}")
            : problem,
        _ when this.ScanReady => "Ready to save",
        _ => "Not started",
    };

    /// <summary>The chosen chapters reach past the book's first or last one.</summary>
    private bool OutOfBook => this.From < this.FirstChapter || this.To > this.LastChapter;

    /// <summary>Whether the list shows a progress bar for this extraction.</summary>
    public bool HasProgress => this.Chapters.Count > 0;

    // -- the scan -----------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScan), nameof(ScanReady), nameof(BookTitle), nameof(ScanSummary),
        nameof(FirstChapter), nameof(LastChapter), nameof(Step), nameof(IsStep1), nameof(IsStep2), nameof(IsStep3),
        nameof(Step1Done), nameof(Step2Done), nameof(NeedsSignIn), nameof(Caption))]
    public partial ScanResult? Scan { get; set; }

    public bool HasScan => this.Scan is not null;

    public bool ScanReady => this.Scan?.Ready == true;

    public bool NeedsSignIn => this.Scan?.Obstacle == Obstacle.SignIn && !this.session.SignedIn;

    public string BookTitle => this.Scan?.BookTitle ?? "";

    public decimal FirstChapter => this.Scan?.FirstNumber ?? 1;

    public decimal LastChapter => Math.Max(this.Scan?.LastNumber ?? 1, 1);

    public string ScanSummary => this.Scan is not { } scan
        ? ""
        : scan.Chapters.Count == 0
            ? "No chapters found."
            : string.Create(CultureInfo.InvariantCulture, $"Chapters {scan.FirstNumber:N0} to {scan.LastNumber:N0}")
                // Numbers the site's titles skip are not chapters it failed to list.
                + (scan.Chapters.Count + scan.Skipped.Count < scan.ChapterSpan
                    ? string.Create(CultureInfo.InvariantCulture, $", {scan.Chapters.Count:N0} listed by the site")
                    : "")
                + (this.session.SignedIn ? ". Signed in." : ".");

    public ObservableCollection<string> ScanNotes { get; } = [];

    public bool HasNotes => this.ScanNotes.Count > 0;

    // -- the range ----------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlan))]
    public partial string PlanSummary { get; set; } = "";

    public bool HasPlan => this.PlanSummary.Length > 0;

    [ObservableProperty]
    public partial bool PlanIsSlow { get; set; }

    // -- steps --------------------------------------------------------------------

    public int Step => this.Stage == Stage.Saving || this.SavedCount > 0 ? 3 : this.ScanReady ? 2 : 1;

    public bool IsStep1 => this.Step == 1;

    public bool IsStep2 => this.Step == 2;

    public bool IsStep3 => this.Step == 3;

    public bool Step1Done => this.Step > 1;

    public bool Step2Done => this.Step > 2;

    // -- chapters and reader ------------------------------------------------------

    public ObservableCollection<ChapterRow> Chapters { get; } = [];

    public ObservableCollection<string> Activity { get; } = [];

    public ObservableCollection<string> Files { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReaderTitle), nameof(ReaderText), nameof(HasReaderChapter))]
    public partial ChapterRow? SelectedChapter { get; set; }

    public bool HasReaderChapter => this.SelectedChapter?.IsReadable == true;

    public string ReaderTitle => this.SelectedChapter?.Heading ?? "";

    public string ReaderText => Paragraphs(this.SelectedChapter?.ReadText());

    public int SavedCount => this.Chapters.Count(row => row.State is ChapterState.Saved or ChapterState.AlreadySaved);

    public int FailedCount => this.Chapters.Count(row => row.State == ChapterState.Failed);

    public double ProgressPercent => this.Chapters.Count == 0
        ? 0
        : 100.0 * (this.SavedCount + this.FailedCount) / this.Chapters.Count;

    public string ProgressLine => this.Chapters.Count == 0
        ? ""
        : string.Create(CultureInfo.InvariantCulture, $"{this.SavedCount} of {this.Chapters.Count} saved")
            + (this.FailedCount > 0 ? string.Create(CultureInfo.InvariantCulture, $", {this.FailedCount} failed") : "");

    [ObservableProperty]
    public partial bool HasOutput { get; set; }

    /// <summary>The log file this extraction writes into, once it has started.</summary>
    public string? LogPath => this.log?.Path;

    /// <summary>What this extraction's rows are marked with in the log: its number and its book or site.</summary>
    internal string LogName => string.Create(CultureInfo.InvariantCulture, $"#{this.Number} {this.Caption}");

    // -- lifecycle ----------------------------------------------------------------

    /// <summary>Stop anything running and let go of the log. The shared browser stays open.</summary>
    public async ValueTask DisposeAsync()
    {
        if (this.closed)
        {
            return;
        }

        this.closed = true;
        this.running?.Cancel();
        this.session.PersonNeeded -= this.OnPersonNeeded;
        this.session.PaceNote -= this.OnPaceNote;
        this.log?.Info("closed", "The extraction was closed.");
        await this.session.DisposeAsync().ConfigureAwait(true);
    }

    /// <summary>Stop at once, for the app closing.</summary>
    internal void Cancel()
    {
        if (this.running is not null)
        {
            this.log?.Warning("app", "The app is closing; stopping this extraction.");
        }

        this.running?.Cancel();
    }

    // -- 1. scan ------------------------------------------------------------------

    private bool CanScan => this.owner.BrowserReady && this.Stage == Stage.Idle && this.NovelUrl.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanScan))]
    private Task ScanAsync() => this.ReadBookAsync(null);

    private bool CanImport => this.Stage == Stage.Idle;

    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportChromeAsync()
    {
        if (await this.owner.Shell.PickChromeBookAsync().ConfigureAwait(true) is { } file && this.CanImport)
        {
            await this.ReadBookAsync(file).ConfigureAwait(true);
        }
    }

    private async Task ReadBookAsync(string? file)
    {
        this.imported = null;
        this.Problem = null;
        this.Scan = null;
        this.ScanNotes.Clear();
        this.OnPropertyChanged(nameof(this.HasNotes));
        this.PlanSummary = "";
        this.ResetChapters([]);
        this.Stage = Stage.Scanning;
        this.Status = file is null ? "Scanning. The browser window shows what is being read." : "Reading Chrome export...";
        this.owner.Remember(this);
        this.session.Pace = this.owner.Pace();
        this.StartLog();
        this.log?.Info("scan", file is null ? "Scanning " + this.NovelUrl.Trim() : "Reading local Chrome export.",
            url: file is null ? this.NovelUrl.Trim() : null);
        using var cancel = this.Begin();
        try
        {
            if (file is not null)
            {
                this.imported = await ChromeBook.LoadAsync(file, cancel.Token).ConfigureAwait(true);
                this.NovelUrl = this.imported.Scan.NovelUrl;
                this.From = this.imported.Scan.FirstNumber;
                this.To = this.imported.Scan.LastNumber;
            }

            var scan = this.imported?.Scan ?? await this.session.ScanAsync(this.NovelUrl, line => this.post(() => this.Log(line)), cancel.Token)
                .ConfigureAwait(true);
            this.Scan = scan;
            foreach (var note in scan.Notes)
            {
                this.ScanNotes.Add(note);
                this.log?.Info("scan-note", note);
            }

            this.OnPropertyChanged(nameof(this.HasNotes));

            // From here on, rows carry the book's name rather than the site's.
            if (this.log is not null)
            {
                this.log.Job = this.LogName;
            }

            this.Log((string.IsNullOrWhiteSpace(scan.BookTitle) ? "Scan:" : $"Scan: {scan.BookTitle.TrimEnd('.')}.") + $" {this.ScanSummary} {scan.Problem}".TrimEnd());
            if (scan.Ready)
            {
                // The person's range is never squeezed to fit the scan: a site
                // that listed only its first chapters this time turned 1-50
                // into 1-2 without a word. A range past the end says so and
                // waits; only another book starts from its whole range.
                var book = BookFiles.FolderName(scan.BookTitle, scan.NovelUrl);
                if (this.rangeBook is not null && !string.Equals(this.rangeBook, book, StringComparison.OrdinalIgnoreCase))
                {
                    this.From = null;
                    this.To = null;
                }

                this.rangeBook = book;
                this.From ??= scan.FirstNumber;
                this.To ??= scan.LastNumber;
                this.UpdatePlan();
                this.Status = file is null ? "Choose the chapters, then press Save." : "Imported from Chrome. Choose the chapters, then press Save.";
            }
            else
            {
                var reason = scan.Problem ?? "The scan could not finish.";
                if (scan.Obstacle == Obstacle.HumanCheck && Uri.TryCreate(scan.NovelUrl, UriKind.Absolute, out var uri)
                    && (uri.Host is "freewebnovel.com" or "www.freewebnovel.com" or "fanmtl.com" or "www.fanmtl.com"
                        or "mtl-novel.com" or "grisianovel.com" or "novelping.com"
                        || (uri.Host == "fictionzone.net" && uri.AbsolutePath.StartsWith("/omniportal/fq/", StringComparison.Ordinal))))
                {
                    reason += " If you can read chapters in regular Chrome, use Open Chapters and choose Import from Chrome here.";
                }

                this.Fail(reason, keepStatus: true);
                this.Status = scan.Obstacle == Obstacle.SignIn ? "Sign in to continue." : "The scan could not finish.";
            }
        }
        catch (SessionException exception)
        {
            this.Fail(exception.Message);
        }
        catch (OperationCanceledException)
        {
            this.Status = "Scan stopped.";
            this.log?.Warning("stopped", "The scan was stopped.");
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            this.Crashed("scan", exception);
        }
        finally
        {
            this.running = null;
            this.Stage = Stage.Idle;
            this.RefreshCommands();
        }
    }

    // -- signing in -----------------------------------------------------------------

    private bool CanSignIn => this.owner.BrowserReady && this.Stage == Stage.Idle && this.NovelUrl.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private async Task SignInAsync()
    {
        this.Problem = null;
        this.StartLog();
        try
        {
            this.Stage = Stage.SigningIn;
            this.log?.Info("sign-in", "Opened the site for the person to sign in.", url: this.NovelUrl.Trim());
            await this.session.BeginSignInAsync(this.NovelUrl).ConfigureAwait(true);
            this.Status = "Sign in to the site in the browser window, then press Done.";
        }
        catch (SessionException exception)
        {
            this.Stage = Stage.Idle;
            this.Fail(exception.Message);
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            this.Stage = Stage.Idle;
            this.Crashed("sign-in", exception);
        }

        this.RefreshCommands();
    }

    private bool CanFinishSignIn => this.Stage == Stage.SigningIn;

    [RelayCommand(CanExecute = nameof(CanFinishSignIn))]
    private async Task FinishSignInAsync()
    {
        bool signedIn;
        try
        {
            signedIn = await this.session.FinishSignInAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            this.Stage = Stage.Idle;
            this.Crashed("sign-in", exception);
            this.RefreshCommands();
            return;
        }

        this.Stage = Stage.Idle;
        this.OnPropertyChanged(nameof(this.NeedsSignIn));
        this.OnPropertyChanged(nameof(this.ScanSummary));
        if (signedIn)
        {
            this.Status = "Signed in. Scan again.";
            this.Log("Signed in to the site.");
        }
        else
        {
            this.Fail("No sign-in was found in the browser. If the site's Google sign-in refused this browser, try signing in with an email and password instead.");
        }

        this.RefreshCommands();
    }

    // -- 2. choose ------------------------------------------------------------------

    partial void OnFromChanged(decimal? value) => this.UpdatePlan();

    partial void OnToChanged(decimal? value) => this.UpdatePlan();

    [RelayCommand]
    private void WholeBook()
    {
        if (this.Scan is { Ready: true } scan)
        {
            this.From = scan.FirstNumber;
            this.To = scan.LastNumber;
        }
    }

    internal void UpdatePlan()
    {
        if (this.Scan is not { Ready: true } scan || this.From is not { } from || this.To is not { } to)
        {
            this.preview = null;
            this.PlanSummary = "";
            this.PlanIsSlow = false;
            this.SaveCommand.NotifyCanExecuteChanged();
            return;
        }

        this.session.Pace = this.owner.Pace();
        this.slowConfirmed = false;
        this.preview = this.imported?.Preview((int)from, (int)to) ?? this.session.Preview(scan, (int)from, (int)to, this.OutputDirectory);

        // The planner keeps to the chapters the scan found, so 1-50 of a
        // scan that found 1-2 would save 1-2. Say so instead of saving less.
        if (this.OutOfBook && this.preview.Plan.Problem is null)
        {
            var problem = string.Create(
                CultureInfo.InvariantCulture,
                $"The scan found chapters {scan.FirstNumber:N0} to {scan.LastNumber:N0} only. Scan again if the site has more, or choose chapters inside those.");
            this.preview = this.preview with { Plan = this.preview.Plan with { Problem = problem }, Summary = problem, Slow = false };
        }

        this.PlanSummary = this.preview.Summary;
        this.PlanIsSlow = this.preview.Slow;
        this.SaveCommand.NotifyCanExecuteChanged();
        this.OnPropertyChanged(nameof(this.RailStatus));
    }

    // -- 3. save --------------------------------------------------------------------

    private bool CanSave => this.Stage == Stage.Idle && this.Scan?.Ready == true && this.preview?.Plan.Problem is null
        && this.preview is not null && (this.Text || this.Pdf);

    partial void OnTextChanged(bool value) => this.SaveCommand.NotifyCanExecuteChanged();

    partial void OnPdfChanged(bool value) => this.SaveCommand.NotifyCanExecuteChanged();

    /// <summary>The folder this extraction's book is saved in.</summary>
    internal string? BookFolder => this.Scan is { } scan
        ? Path.Combine(this.imported is null ? this.OutputDirectory : Path.Combine(this.OutputDirectory, "Chrome imports"),
            BookFiles.FolderName(scan.BookTitle, scan.NovelUrl))
        : null;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (this.Scan is not { } scan || this.preview is not { } plan || plan.Plan.Problem is not null)
        {
            return;
        }

        // A long walk is asked about first: hundreds of extra pages take
        // time, and are what makes a site start asking for checks.
        if (plan.Slow && !this.slowConfirmed)
        {
            this.slowConfirmed = true;
            this.Problem = $"{plan.Summary} The site lists no closer chapter to start from. Press Save again to go ahead, or sign in to the site first so the app can find these chapters directly.";
            return;
        }

        this.Problem = null;
        this.Files.Clear();
        // A number the site's titles skip is no chapter: "49 of 49", not "50 of 50".
        this.ResetChapters([.. Enumerable.Range(plan.From, plan.To - plan.From + 1).Where(n => !scan.Skipped.Contains(n))]);
        this.CurrentTab = Tab.Chapters;
        this.Stage = Stage.Saving;
        this.Status = "Saving...";
        this.owner.Remember(this);
        this.session.Pace = this.owner.Pace();
        this.StartLog();
        this.PaceNote = this.imported is null ? this.session.CurrentPaceNote : null;
        this.log?.Info("save", $"Save pressed: chapters {plan.From}-{plan.To}. {plan.Summary}", url: scan.NovelUrl);
        this.LogSettings();
        using var cancel = this.Begin();
        try
        {
            IPipelineObserver observer = new Observer(this);
            if (this.log is { } csv)
            {
                observer = csv.Observe(observer);
            }

            var result = this.imported is { } local
                ? await local.SaveAsync(plan, this.OutputDirectory, this.session.Pace, this.Text, this.Pdf, this.StartOver,
                    observer, cancel.Token).ConfigureAwait(true)
                : await this.session.SaveAsync(scan, plan, this.OutputDirectory, this.Text, this.Pdf, this.StartOver,
                    observer, cancel.Token).ConfigureAwait(true);
            foreach (var file in result.Files)
            {
                this.savedFolder = Path.GetDirectoryName(file);
                this.Files.Add(Path.GetFileName(file));
                this.log?.Info("file", "Wrote " + file);
            }

            // From the result, not the rows: the last reports can still be
            // on their way to the list when the run returns.
            var skipped = Enumerable.Range(plan.From, plan.To - plan.From + 1).Where(scan.Skipped.Contains).ToList();
            var total = plan.To - plan.From + 1 - skipped.Count;
            var saved = total - result.Missing.Count;
            this.HasOutput = result.Files.Count > 0 || saved > 0;
            this.Status = result.Stopped
                ? $"Stopped. {saved} of {total} saved. Press Save to carry on."
                : result.Outcome switch
                {
                    PipelineOutcome.Ok => string.Create(CultureInfo.InvariantCulture, $"Done. {saved} of {total} saved.")
                        + (skipped.Count > 0 ? $" The site has no chapter {BookFiles.Ranges(skipped)}: its titles skip that number." : ""),
                    PipelineOutcome.Refused => "This folder holds another book's progress. Tick Start over, or choose another folder.",
                    _ when result.NotOnSite.Count > 0 && result.NotOnSite.Count == result.Missing.Count => string.Create(CultureInfo.InvariantCulture,
                        $"{saved} of {total} saved. The site has no page for chapter(s) {BookFiles.Ranges(result.NotOnSite)}."),
                    _ when result.NotOnSite.Count > 0 => string.Create(CultureInfo.InvariantCulture,
                        $"{saved} of {total} saved, {result.Missing.Count} not. The site has no page for chapter(s) {BookFiles.Ranges(result.NotOnSite)}; press Save again to retry the rest."),
                    _ => string.Create(CultureInfo.InvariantCulture,
                        $"{saved} of {total} saved, {result.Missing.Count} not. Press Save again to retry the rest."),
                };
            if (result.Outcome == PipelineOutcome.Refused)
            {
                this.Problem = this.Status;
            }

            // Anything that may have been skipped or doubled is said, by
            // chapter number, where the person reads the result.
            this.ApplyMissedRecords(result);
            var flagged = this.FlagIntegrity(result.SameText);
            foreach (var (message, chapters) in flagged)
            {
                var which = BookFiles.Ranges(chapters);
                this.Status += $" {message.Replace("{0}", which, StringComparison.Ordinal)}";
                this.log?.Warning("check", message.Replace("{0}", which, StringComparison.Ordinal));
            }

            // Said when all is well too, so no warning is never mistaken for
            // a check that did not run.
            var checkedCount = this.Chapters.Count(row => row.State == ChapterState.Saved && row.Checked);
            if (this.imported is null && flagged.Count == 0 && checkedCount > 0)
            {
                var all = string.Create(CultureInfo.InvariantCulture,
                    $"{(checkedCount == 1 ? "The chapter" : $"All {checkedCount} chapters")} saved this time were checked against the site's pages: nothing left out, nothing saved twice.");
                this.Status += " " + all;
                this.log?.Info("check", all);
            }

            // Nobody reads 500 chapters before pasting them into a voice, so
            // a chapter that came out far shorter than the rest is named.
            var shortOnes = this.FlagShortChapters();
            if (shortOnes.Count > 0)
            {
                var which = BookFiles.Ranges(shortOnes);
                this.Status += $" Chapter(s) {which} came out much shorter than the rest; open them in the Reader to check.";
                this.log?.Warning("short", $"Chapter(s) {which} are much shorter than the book's other chapters.");
            }

            var finished = result.Outcome == PipelineOutcome.Ok ? "info" : "warning";
            this.log?.Write(finished, "finished", null, null, this.Status
                + (result.Missing.Count > 0 ? " Missing: " + BookFiles.Ranges(result.Missing) + "." : ""));
        }
        catch (SessionException exception)
        {
            this.Fail(exception.Message);
        }
        catch (OperationCanceledException)
        {
            this.HasOutput = this.SavedCount > 0;
            this.Status = $"Stopped. {this.ProgressLine}. Press Save to carry on.";
            this.log?.Warning("stopped", this.Status);
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            this.HasOutput = this.SavedCount > 0;
            this.Crashed("save", exception);
        }
        finally
        {
            this.running = null;
            this.PersonMessage = null;
            this.Stage = Stage.Idle;
            this.RefreshProgress();
            this.RefreshCommands();
        }
    }

    private bool CanStop => this.Stage is Stage.Scanning or Stage.Saving;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        // Everything about stopping is said before cancelling: the run can
        // finish inside Cancel, and its final message must be the last word.
        this.Stage = Stage.Stopping;
        this.Status = "Stopping...";
        this.log?.Info("stop", "Stop pressed.");
        this.running?.Cancel();
    }

    private bool CanClose => !this.IsBusy && !this.IsSigningIn;

    [RelayCommand(CanExecute = nameof(CanClose))]
    private Task CloseAsync() => this.owner.CloseJobAsync(this);

    /// <summary>Bring this extraction's check to the front of the browser.</summary>
    internal Task<bool> ShowCheckAsync() => this.session.ShowCheckAsync();

    // -- files ----------------------------------------------------------------------

    [RelayCommand]
    private async Task ChooseFolderAsync()
    {
        if (await this.owner.Shell.PickFolderAsync(this.OutputDirectory).ConfigureAwait(true) is { } folder)
        {
            this.OutputDirectory = folder;
        }
    }

    [RelayCommand]
    private async Task OpenFolderAsync()
    {
        // Where this book was really saved: a same-titled book from another
        // site gets a folder of its own.
        var folder = this.savedFolder ?? this.BookFolder ?? this.OutputDirectory;
        await this.owner.Shell.OpenFolderAsync(Directory.Exists(folder) ? folder : this.OutputDirectory).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CopyChapterAsync()
    {
        if (this.SelectedChapter is { } chapter && chapter.ReadText() is { } text)
        {
            // As the TXT book has it: with or without the heading, and ready
            // for a voice if that is asked for in Settings.
            var copy = BookFiles.Chapter(chapter.Heading, text, !this.owner.LeaveOutHeadings, this.owner.ForSpeech);
            await this.owner.Shell.CopyTextAsync(copy).ConfigureAwait(true);
            this.Status = "Copied.";
        }
    }

    [RelayCommand]
    private void ShowTab(Tab tab) => this.CurrentTab = tab;

    [RelayCommand]
    private void DismissProblem() => this.Problem = null;

    // -- helpers --------------------------------------------------------------------

    /// <summary>A blank line between paragraphs, which chapter text keeps to one newline.</summary>
    internal static string Paragraphs(string? text) =>
        string.IsNullOrEmpty(text)
            ? ""
            : string.Join("\n\n", text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is { } name && RailInputs.Contains(name))
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(this.RailStatus)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(this.Caption)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(this.HasProgress)));
            this.owner.JobChanged(this);
        }
    }

    partial void OnStageChanged(Stage value)
    {
        this.OnPropertyChanged(nameof(this.HasPaceNote));
        this.RefreshCommands();
        this.CloseCommand.NotifyCanExecuteChanged();
    }

    partial void OnNovelUrlChanged(string value)
    {
        if (this.imported is { } book && value != book.Scan.NovelUrl)
        {
            this.imported = null;
            this.Scan = null;
            this.UpdatePlan();
        }

        this.ScanCommand.NotifyCanExecuteChanged();
        this.SignInCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedChapterChanged(ChapterRow? value)
    {
        if (value?.IsReadable == true)
        {
            this.CurrentTab = Tab.Reader;
        }
    }

    internal void RefreshCommands()
    {
        this.ImportChromeCommand.NotifyCanExecuteChanged();
        this.ScanCommand.NotifyCanExecuteChanged();
        this.SignInCommand.NotifyCanExecuteChanged();
        this.FinishSignInCommand.NotifyCanExecuteChanged();
        this.SaveCommand.NotifyCanExecuteChanged();
        this.StopCommand.NotifyCanExecuteChanged();
        this.CloseCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Exceptions a single extraction survives: anything but the runtime itself failing.</summary>
    private static bool IsRecoverable(Exception exception) =>
        exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    private static string FirstLine(string text) =>
        text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? text.Trim();

    private void OnPersonNeeded(object? sender, string? message) => this.post(() =>
    {
        this.PersonMessage = message;
        if (message is null)
        {
            this.log?.Info("person", "The person finished in the browser, or the wait ended.");
        }
        else
        {
            this.log?.Warning("person", message);
        }
    });

    /// <summary>
    /// Start writing this extraction's rows into the app's one log, if logs
    /// are kept. Checked before each scan and save, so turning logs off in
    /// Settings takes effect from the next one.
    /// </summary>
    private void StartLog()
    {
        if (!this.owner.KeepLog || this.owner.Log is not { } common)
        {
            this.log = null;
            return;
        }

        if (this.log is not null)
        {
            this.log.Job = this.LogName;
            return;
        }

        this.log = common.For(this.LogName);
        this.log.Info("started", $"TOC Extractor {MainViewModel.Version} on {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}).");
        this.LogSettings();
        this.OnPropertyChanged(nameof(this.LogPath));
    }

    /// <summary>The settings as they stand, logged at the scan and again at each save.</summary>
    /// <remarks>
    /// Only at the scan, the log named the folder the window held then:
    /// three books saved to "Dragon Ball\ch 301-400" were logged with the
    /// output of the extraction before, "The Smiling Death\ch 151-200".
    /// </remarks>
    private void LogSettings()
    {
        var pace = this.owner.Pace();
        this.log?.Info("settings", string.Create(
            CultureInfo.InvariantCulture,
            $"{pace.Concurrency} at once, {pace.MinDelaySeconds:0.#}-{pace.MaxDelaySeconds:0.#}s between pages, keep links {pace.IncludeLinks}, remove ad markers {pace.StripAds}, output {this.OutputDirectory}"));
    }

    private CancellationTokenSource Begin()
    {
        this.running = new CancellationTokenSource();
        return this.running;
    }

    private void Fail(string message, bool keepStatus = false)
    {
        this.Problem = message;
        if (!keepStatus)
        {
            this.Status = "";
        }

        this.Log(message, toCsv: false);
        this.log?.Write("error", "problem", null, null, message);
    }

    /// <summary>Something no one planned for. The extraction stops; the others carry on; the log keeps the details.</summary>
    private void Crashed(string during, Exception exception)
    {
        this.log?.Error("crash", exception, $"during {during}");
        AppLog.Error("crash", exception, $"extraction {this.Number}, during {during}");
        this.Problem = $"Something went wrong during the {during}: {exception.Message} The details are in the log (Settings, Open log folder). The other extractions are not affected.";
        this.Status = "";
        this.Log($"Something went wrong during the {during}: {exception.GetType().Name}: {exception.Message}", toCsv: false);
    }

    private void Log(string line) => this.Log(line, toCsv: true);

    private void Log(string line, bool toCsv)
    {
        if (toCsv)
        {
            this.log?.Write(CsvLog.LevelOf(line), line.StartsWith("scan", StringComparison.OrdinalIgnoreCase) ? "scan" : "message", null, null, line);
        }

        this.Activity.Add(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + line);
        if (this.Activity.Count > 3000)
        {
            this.Activity.RemoveAt(0);
        }
    }

    /// <summary>A removed line seen in this many chapters of one book is the site's own furniture, not story.</summary>
    private const int FurnitureAfter = 3;

    /// <summary>
    /// Mark saved chapters where text on the page may have been left out,
    /// text appears twice, or two chapters have the same text. Returns what
    /// to tell the person, each with its chapters.
    /// </summary>
    /// <remarks>
    /// A long line left out of many chapters of one book is a notice the
    /// site repeats on every page ("If you find any errors, report them"),
    /// which is exactly what should be left out, so it does not count.
    /// </remarks>
    internal List<(string Message, List<int> Chapters)> FlagIntegrity(IReadOnlyList<IReadOnlyList<int>> sameText)
    {
        var saved = this.Chapters.Where(row => row.State == ChapterState.Saved).ToList();
        var seen = saved.SelectMany(row => row.LeftOutLines.Distinct(StringComparer.Ordinal))
            .GroupBy(line => line, StringComparer.Ordinal)
            .Where(group => group.Count() >= FurnitureAfter)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        List<int> leftOut = [];
        List<int> doubled = [];
        foreach (var row in saved)
        {
            row.LeftOut = row.LeftOutLines.Any(line => !seen.Contains(line));
            if (row.LeftOut)
            {
                leftOut.Add(row.Number);
            }

            if (row.Doubled)
            {
                doubled.Add(row.Number);
            }
        }

        List<int> same = [];
        foreach (var group in sameText)
        {
            foreach (var number in group)
            {
                if (this.rowsByNumber.TryGetValue(number, out var row))
                {
                    row.SameTextAs = group.First(other => other != number);
                }

                same.Add(number);
            }
        }

        List<(string, List<int>)> messages = [];
        if (leftOut.Count > 0)
        {
            messages.Add(("Chapter(s) {0}: some text on the site's page was not saved; open them in the Reader to check.", leftOut));
        }

        if (doubled.Count > 0)
        {
            messages.Add(("Chapter(s) {0}: some text was saved twice; open them in the Reader to check.", doubled));
        }

        if (same.Count > 0)
        {
            messages.Add(("Chapter(s) {0}: saved with the same text as another chapter; the site may have shown one page for both.", same));
        }

        return messages;
    }

    /// <summary>
    /// Mark saved chapters far shorter than this book's usual length: a
    /// quarter of the typical chapter, in a book whose chapters are long
    /// enough for that to mean something. Returns their numbers.
    /// </summary>
    internal List<int> FlagShortChapters()
    {
        var saved = this.Chapters.Where(row => row.State == ChapterState.Saved && row.Words > 0).ToList();
        if (saved.Count < 4)
        {
            return [];
        }

        var typical = saved.Select(row => row.Words).Order().ElementAt(saved.Count / 2);
        if (typical < 400)
        {
            return [];
        }

        var threshold = typical / 4;
        List<int> flagged = [];
        foreach (var row in saved)
        {
            row.Short = row.Words < threshold;
            if (row.Short)
            {
                flagged.Add(row.Number);
            }
        }

        return flagged;
    }

    /// <summary>Show a saved chapter in its row. False if the row is not in this range.</summary>
    private bool ApplyRecord(ChapterRecord record)
    {
        if (!this.rowsByNumber.TryGetValue(record.Index, out var row))
        {
            return false;
        }

        row.Title = record.Title;

        // The reader opens the chapter's file when it is shown; only a
        // chapter with no file is kept in memory.
        row.TextLength = record.Text.Length;
        row.File = record.SavedAs;
        row.Text = record.SavedAs is null ? record.Text : null;
        row.Words = CountWords(record.Text);
        if (record.Audit is { } audit)
        {
            row.Checked = true;
            row.LeftOutLines = audit.LeftOutLong;
            row.LeftOutWords = audit.LeftOutWords;
            row.Doubled = audit.DoubledText;
        }

        row.State = ChapterState.Saved;
        return true;
    }

    /// <summary>
    /// Every chapter the run saved, in its row, before anything is judged
    /// from the rows. Reports travel to the window separately and the last
    /// can still be on their way when the run returns; judging without them
    /// would miss the last chapters' flags. A report arriving later only
    /// refines the row (it names the chapter's file).
    /// </summary>
    private void ApplyMissedRecords(RangeResult result)
    {
        foreach (var record in result.Run?.Completed ?? [])
        {
            if (this.rowsByNumber.TryGetValue(record.Index, out var row) && row.State != ChapterState.Saved)
            {
                this.ApplyRecord(record);
            }
        }

        // In the book but not fetched this time: saved by an earlier run, or
        // printed by the site on the page before it ("Chapter 31/32"), with
        // no page of its own. Either way it is not still to come.
        if (!result.Stopped && result.Outcome != PipelineOutcome.Refused)
        {
            var missing = result.Missing.ToHashSet();
            foreach (var row in this.Chapters)
            {
                if (row.State is not (ChapterState.Saved or ChapterState.AlreadySaved or ChapterState.Failed) && !missing.Contains(row.Number))
                {
                    row.State = ChapterState.AlreadySaved;
                    if (this.rowsByNumber.TryGetValue(row.Number - 1, out var before) && before.State == ChapterState.Saved)
                    {
                        row.Detail = "On the same page as the chapter before it, and saved with it.";
                    }
                }
            }
        }

        this.RefreshProgress();
    }

    /// <summary>Words in a text, counted without splitting it into a copy.</summary>
    internal static int CountWords(string text)
    {
        var words = 0;
        var inWord = false;
        foreach (var c in text)
        {
            var space = char.IsWhiteSpace(c);
            if (!space && !inWord)
            {
                words++;
            }

            inWord = !space;
        }

        return words;
    }

    private void RefreshProgress()
    {
        this.OnPropertyChanged(nameof(this.SavedCount));
        this.OnPropertyChanged(nameof(this.FailedCount));
        this.OnPropertyChanged(nameof(this.ProgressPercent));
        this.OnPropertyChanged(nameof(this.ProgressLine));
        this.OnPropertyChanged(nameof(this.StatusShown));
        this.OnPropertyChanged(nameof(this.Step));
        this.OnPropertyChanged(nameof(this.IsStep1));
        this.OnPropertyChanged(nameof(this.IsStep2));
        this.OnPropertyChanged(nameof(this.IsStep3));
        this.OnPropertyChanged(nameof(this.Step1Done));
        this.OnPropertyChanged(nameof(this.Step2Done));
    }

    private void ResetChapters(IReadOnlyList<int> numbers)
    {
        this.SelectedChapter = null;
        this.Chapters.Clear();
        this.rowsByNumber.Clear();
        var titles = this.Scan?.Chapters.ToDictionary(c => c.Number, c => c.Title) ?? [];
        foreach (var number in numbers)
        {
            var row = new ChapterRow(number, "") { Title = titles.GetValueOrDefault(number) };
            this.Chapters.Add(row);
            this.rowsByNumber[number] = row;
        }

        this.RefreshProgress();
    }

    /// <summary>Carries pipeline reports onto the UI thread. The CSV log has already written them.</summary>
    private sealed class Observer(JobViewModel owner) : IPipelineObserver
    {
        public void Log(string line) => owner.post(() => owner.Log(line, toCsv: false));

        public void Record(ChapterRecord record) => owner.post(() =>
        {
            if (owner.ApplyRecord(record))
            {
                owner.RefreshProgress();

                // A report can arrive after the run has ended; the final
                // message must win.
                if (owner.Stage == Stage.Saving)
                {
                    owner.Status = owner.ProgressLine;
                }
            }
        });

        /// <summary>
        /// A page passed on the way to the range. Reaching chapter 51 from
        /// chapter 1 on a careful site takes minutes before anything is
        /// saved, and a window that said only "Saving..." all that time
        /// looked stuck.
        /// </summary>
        public void Trace(FetchTrace trace)
        {
            if (trace.Event == "writing")
            {
                owner.post(() =>
                {
                    if (owner.Stage == Stage.Saving)
                    {
                        owner.Status = owner.ProgressLine + ". Writing the book"
                            + (owner.Pdf ? "; PDFs are made a few at a time, so this can take a moment when several books finish together." : ".");
                    }
                });
                return;
            }

            if (trace.Event != "step" || trace.Chapter is not { } number)
            {
                return;
            }

            owner.post(() =>
            {
                if (owner.Stage == Stage.Saving && owner.Chapters.Count > 0 && number < owner.Chapters[0].Number)
                {
                    var first = owner.Chapters[0].Number;
                    owner.Status = string.Create(
                        CultureInfo.InvariantCulture,
                        $"Getting to chapter {first} by following the site's next links: at chapter {number} of {first - 1}. Nothing is saved from these pages.");
                }
            });
        }

        public void Failure(FailedChapter failure) => owner.post(() =>
        {
            if (owner.rowsByNumber.TryGetValue(failure.Index, out var row))
            {
                row.Detail = failure.Detail;
                row.State = ChapterState.Failed;
                owner.RefreshProgress();
            }
        });
    }
}
