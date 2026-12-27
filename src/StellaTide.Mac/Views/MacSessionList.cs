using StellaTide.Application;
using StellaTide.Localization;
using StellaTide.Views.Controls;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal sealed record SessionRow(CodexTurnStatus Status, SessionDetailRow Details);
internal sealed record SessionPage(int Total, int Index, int Count, SessionRow[] Rows);

// AppKit owns the pages and session clocks. Only the visible page has a title
// request. Replacing it also detaches replies that arrive after cancellation.
internal sealed class MacSessionList(Action changed) : IDisposable
{
    internal const int MaxPageSize = 6;
    private int _pageSize = MaxPageSize;
    private readonly SessionActivityDetails _details = new();
    private IReadOnlyList<CodexSessionActivity>? _last;
    private CodexSessionActivity[] _ordered = [];
    private ICodexSessionMetadataReader? _reader;
    private volatile TitleRequest? _titles;
    private int _page;
    private string? _summaryLanguage;

    internal IReadOnlyList<CodexSessionActivity> Sessions => _ordered;
    internal CodexTurnStatus[] IconStates { get; private set; } = [];
    internal string Summary { get; private set; } = "";

    internal void Update(MacActivityState state, DateTimeOffset now)
    {
        if (!ReferenceEquals(_last, state.Sessions) || !ReferenceEquals(state.Titles, _reader))
        {
            _last = state.Sessions;
            _ordered = TaskbarActivityLayout.OrderedSessions(state.Sessions);
            // The menu clock and download progress render much more often than
            // the session order changes. Use this same ordering for the icon.
            IconStates = Array.ConvertAll(_ordered, session => session.Status);
            _details.Update(_ordered, now);
            _page = Math.Min(_page, Math.Max(0, PageCount - 1));
            if (_reader != state.Titles || _titles != null && !VisibleIds().SequenceEqual(_titles.Ids))
                ClearTitles();
            _reader = state.Titles;
        }
        else if (_summaryLanguage == Strings.Current.Culture.Name) return;

        _summaryLanguage = Strings.Current.Culture.Name;
        Summary = _ordered.Length == 0 ? "" : "\n" + string.Join(Text("，", ", "),
            _ordered.GroupBy(s => s.Status).Select(g => $"{SessionActivityDetails.StateLabel(g.Key)} × {g.Count()}"));
    }

    private int PageCount => (_ordered.Length + _pageSize - 1) / _pageSize;
    private string[] VisibleIds() => _ordered.Skip(_page * _pageSize).Take(_pageSize).Select(s => s.SessionId).ToArray();

    internal void Move(int by)
    {
        _page = Math.Clamp(_page + by, 0, Math.Max(0, PageCount - 1));
        ClearTitles();
    }

    internal SessionPage? Page(DateTimeOffset now, bool visible, int size = MaxPageSize)
    {
        if (_ordered.Length == 0) return null;
        if (size != _pageSize)
        {
            // Keep the first visible session on screen as other sections resize.
            _page = _page * _pageSize / size;
            _pageSize = size;
            if (_titles != null && !VisibleIds().SequenceEqual(_titles.Ids)) ClearTitles();
        }
        if (visible && _reader != null && _titles == null)
        {
            var request = new TitleRequest(VisibleIds());
            _titles = request;
            _ = ReadTitlesAsync(request, _reader);
        }
        var titles = visible ? _titles?.Values : null;
        var rows = _ordered.Skip(_page * _pageSize).Take(_pageSize)
            .Select(s => new SessionRow(s.Status, _details.Describe(s.SessionId,
                titles?.GetValueOrDefault(s.SessionId), now))).ToArray();
        return new(_ordered.Length, _page, PageCount, rows);
    }

    private async Task ReadTitlesAsync(TitleRequest request, ICodexSessionMetadataReader reader)
    {
        try
        {
            var token = request.Timeout.Token;
            var values = await reader.ReadAsync(request.Ids, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || _titles != request) return;
            request.Values = values;
            changed();
        }
        catch (Exception)
        {
            // An unnamed thread or unavailable optional lookup keeps its local number.
        }
    }

    internal void Hide()
    {
        _page = 0;
        ClearTitles();
    }

    // A temporary detail page releases names just like closing the popover,
    // but keeps the first visible session for the trip back home.
    internal void ClearTitles()
    {
        var old = _titles;
        _titles = null;
        old?.Dispose();
    }

    public void Dispose() => Hide();

    private sealed class TitleRequest(string[] ids) : IDisposable
    {
        internal readonly string[] Ids = ids;
        internal readonly CancellationTokenSource Timeout = new(TimeSpan.FromSeconds(5));
        internal volatile IReadOnlyDictionary<string, CodexSessionMetadata>? Values;

        public void Dispose()
        {
            Timeout.Cancel();
            Timeout.Dispose();
        }
    }
}
