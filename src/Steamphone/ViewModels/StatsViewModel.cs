using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Steamphone.Core;
using Steamphone.Core.Localization;

namespace Steamphone.ViewModels;

public enum StatsView { Games, Days, Weeks }

public partial class StatsViewModel(AppDatabase database, PlaytimeTracker tracker, SteamGameCatalog catalog) : BaseViewModel
{
    private const int Days = 7;
    private const int Weeks = 8;
    private CancellationTokenSource? namesLifetime;
    private IReadOnlyList<PlaytimeStats> sessions = [];
    private DateTime? firstSessionUtc;
    private int pagesBack;
    private TimeZoneInfo zone = TimeZoneInfo.Local;
    public ObservableCollection<GameTotalRowViewModel> Games { get; } = [];
    public ObservableCollection<SessionRowViewModel> Sessions { get; } = [];
    [ObservableProperty] private string totalTime = "";
    [ObservableProperty] private int gameCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsGames), nameof(IsPeriods))] private StatsView view;
    [ObservableProperty] private IReadOnlyList<PeriodBar> bars = [];
    [ObservableProperty] private PeriodBar? selectedBar;
    [ObservableProperty] private string windowTitle = "";
    [ObservableProperty] private string windowTotal = "";
    [ObservableProperty] private string selectedTitle = "";
    [ObservableProperty] private string selectedTotal = "";
    [ObservableProperty] private bool canGoBack;
    [ObservableProperty] private bool canGoForward;
    public bool IsGames => View == StatsView.Games;
    public bool IsPeriods => !IsGames;
    public void Deactivate() { namesLifetime?.Cancel(); namesLifetime?.Dispose(); namesLifetime = null; }

    public override Task RefreshAsync() => PerformAsync(LoadAsync);
    private async Task LoadAsync()
    {
        Deactivate();
        namesLifetime = new();
        var token = namesLifetime.Token;
        // The phone's time zone may have changed since the last visit.
        TimeZoneInfo.ClearCachedData();
        zone = TimeZoneInfo.Local;
        await tracker.FlushAsync();
        var totals = await database.GetTotalsAsync();
        var cached = await catalog.GetCachedNamesAsync(totals.Select(x => (uint)x.SteamAppId));
        firstSessionUtc = await database.GetFirstSessionUtcAsync();
        if (token.IsCancellationRequested) return;
        Games.Clear();
        foreach (var total in totals)
        {
            var row = new GameTotalRowViewModel(total);
            if (cached.TryGetValue(row.SteamAppId, out var name)) row.SteamGameName = name;
            Games.Add(row);
        }
        GameCount = Games.Count;
        TotalTime = Text.Duration(totals.Sum(x => x.DurationTicks));
        _ = SteamGameRowViewModel.LoadNamesAsync(Games.ToArray(), catalog, token);
        await LoadPeriodsAsync(SelectedBar?.Period.FirstDay);
    }

    private async Task LoadPeriodsAsync(DateOnly? keepSelected)
    {
        if (IsGames) return;
        var kind = View == StatsView.Days ? PeriodKind.Day : PeriodKind.Week;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone));
        var window = PlaytimeCalendar.Window(kind, today, pagesBack, kind == PeriodKind.Day ? Days : Weeks, zone);
        sessions = await database.GetSessionsAsync(window[0].StartUtc, window[^1].EndUtc);
        var durations = window.Select(period => sessions.Sum(x => PlaytimeCalendar.Share(x, period.StartUtc, period.EndUtc))).ToArray();
        // Bars are compared by value. Without this, an equal new bar would keep the old selection and session list.
        SelectedBar = null;
        var most = Math.Max(1, durations.Max());
        Bars = window.Select((period, i) => new PeriodBar(period, kind, durations[i], (double)durations[i] / most, Text)).ToArray();
        WindowTitle = PeriodBar.Range(window[0].FirstDay, window[^1].LastDay, Text);
        WindowTotal = Text.Duration(durations.Sum());
        CanGoForward = pagesBack > 0;
        CanGoBack = firstSessionUtc is { } first && first < window[0].StartUtc;
        // Keep the selection after a reload. Otherwise, select the newest period with playtime.
        SelectedBar = Bars.FirstOrDefault(x => x.Period.FirstDay == keepSelected) ??
            Bars.LastOrDefault(x => x.DurationTicks > 0) ?? Bars[^1];
    }

    partial void OnSelectedBarChanged(PeriodBar? value)
    {
        Sessions.Clear();
        SelectedTitle = value?.Title ?? "";
        SelectedTotal = value is null ? "" : Text.Duration(value.DurationTicks);
        if (value is null) return;
        foreach (var session in sessions)
        {
            var share = PlaytimeCalendar.Share(session, value.Period.StartUtc, value.Period.EndUtc);
            // Keep sessions of zero seconds visible on the day they started, so they can be deleted.
            var started = session.StartedUtcTicks >= value.Period.StartUtc.Ticks && session.StartedUtcTicks < value.Period.EndUtc.Ticks;
            if (share > 0 || started)
                Sessions.Add(new(session, share, session.SessionId == tracker.ActiveSessionId, zone, Text));
        }
    }

    [RelayCommand] private Task SelectViewAsync(StatsView value) => PerformAsync(async () =>
    {
        if (View == value) return;
        View = value;
        pagesBack = 0;
        await LoadPeriodsAsync(null);
    });
    [RelayCommand] private void SelectBar(PeriodBar value)
    {
        SelectedBar = value;
        // The details are far from the bars in the reading order, so announce them.
        SemanticScreenReader.Default.Announce($"{value.Description}, {Text.Count("Sessions", Sessions.Count)}");
    }
    [RelayCommand] private Task OlderAsync() => MoveAsync(1);
    [RelayCommand] private Task NewerAsync() => MoveAsync(-1);
    private Task MoveAsync(int pages) => PerformAsync(async () =>
    {
        if (pages > 0 ? !CanGoBack : !CanGoForward) return;
        pagesBack += pages;
        await LoadPeriodsAsync(null);
    });
    [RelayCommand] private Task ReloadAsync() => RefreshAsync();

    [RelayCommand] private Task DeleteSessionAsync(SessionRowViewModel row) => PerformAsync(async () =>
    {
        if (tracker.ActiveSessionId == row.SessionId) throw new AppException(AppError.ActiveSession);
        if (!await Shell.Current.DisplayAlertAsync(Text["Stats_DeleteTitle"],
            Text.Format("Stats_DeleteText", row.DisplayName, row.FullRange, row.FullDuration), Text["Delete"], Text["Cancel"])) return;
        await tracker.DeleteSessionAsync(row.SessionId);
        await LoadAsync();
    });
}

/// <summary>One bar in the chart. Fraction is relative to the longest bar in view.</summary>
public sealed record PeriodBar(PlaytimePeriod Period, PeriodKind Kind, long DurationTicks, double Fraction, AppText Text)
{
    public string Title => Kind == PeriodKind.Day ? Period.FirstDay.ToString("dddd, d MMMM", Text.Culture)
        : Range(Period.FirstDay, Period.LastDay, Text);
    public string AxisLabel => Kind == PeriodKind.Day ? Period.FirstDay.ToString("ddd", Text.Culture).TrimEnd('.')
        : Period.FirstDay.ToString("d/M", System.Globalization.CultureInfo.InvariantCulture);
    public string ValueLabel => DurationTicks == 0 ? "" : Text.ShortDuration(DurationTicks);
    public string Description => $"{Title}, {Text.Duration(DurationTicks)}";
    public static string Range(DateOnly first, DateOnly last, AppText text) =>
        $"{first.ToString(first.Year == last.Year ? "d MMM" : "d MMM yyyy", text.Culture)} – {last.ToString("d MMM yyyy", text.Culture)}";
}

public sealed class SessionRowViewModel(PlaytimeStats session, long share, bool active, TimeZoneInfo zone, AppText text)
{
    private readonly DateTime start = Local(session.StartedUtcTicks, zone);
    private readonly DateTime end = Local(Math.Max(session.StartedUtcTicks, session.LastObservedUtcTicks), zone);
    private static DateTime Local(long ticks, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeFromUtc(new DateTime(ticks, DateTimeKind.Utc), zone);
    private string Format(DateTime value) => value.ToString("d MMM, HH:mm", text.Culture);

    public string SessionId => session.SessionId;
    public string DisplayName => session.DisplayName;
    public string FullRange => start.Date == end.Date ? $"{Format(start)}–{end:HH:mm}" : $"{Format(start)} – {Format(end)}";
    public string FullDuration => text.Duration(session.DurationTicks);
    public string Duration => share == session.DurationTicks ? FullDuration
        : text.Format("Stats_PartOfSession", text.Duration(share), FullDuration);
    public bool CanDelete => !active;
    public bool IsActive => active;
    public string DeleteDescription => text.Format("Stats_DeleteDescription", DisplayName, FullRange);
}
