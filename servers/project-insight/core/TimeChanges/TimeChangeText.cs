using System.Text;

namespace ProjectInsightMCP.TimeChanges;

/// <summary>
/// The text block of every time-change result. It must read on its own (clients without cards
/// show only this) and tell the model what to do next.
/// </summary>
public static class TimeChangeText
{
    /// <param name="today">The user's date, so dates in another year are shown with their year.</param>
    public static string For(TimeChangesView view, DateOnly today) => view.Kind switch
    {
        "needs_clarification" => Clarify(view.Clarifications ?? new()),
        "draft" when view.Draft is { } d => Draft(d, today),
        _ => view.Message ?? "Something went wrong."
    };

    private static string Clarify(List<Clarification> items)
    {
        var sb = new StringBuilder("No draft was created. Resolve these and call plan_time_changes again:");
        foreach (var c in items)
        {
            sb.Append($"\n- Change {c.ChangeIndex + 1}: {c.Message}");
            if (c.Candidates.Count > 0)
                sb.Append(" Candidates: ").Append(string.Join("; ", c.Candidates.Select(x => $"{x.Name} ({x.Id})")));
        }
        return sb.ToString();
    }

    private static string Draft(DraftView d, DateOnly today)
    {
        var t = d.Totals;
        var reverseFailed = d.Rows.Where(r => r.Outcome == RowOutcome.ReverseFailed).ToList();
        // Changes that may be in PI after a failed commit: a reversal PI refused, a write PI didn't
        // answer, or, after an interrupted commit, any row without a recorded outcome.
        var toCheck = d.Status != DraftStatus.Failed ? new List<DraftRow>()
            : d.Rows.Where(r => r.Outcome is RowOutcome.ReverseFailed or RowOutcome.Unknown
                                || (d.OutcomeUnknown == true && r.Outcome is null or RowOutcome.Applied)).ToList();
        var mayBeChanged = d.OutcomeUnknown == true || toCheck.Count > 0;
        var sb = new StringBuilder();
        sb.Append(d.Status switch
        {
            DraftStatus.Draft =>
                $"{(d.UndoOf is null ? "Draft" : $"Undo draft (reverses {d.UndoOf})")} {d.Id}: {Count(t.Changes, "change", "changes")} " +
                $"across {Count(t.Days, "day", "days")} for {Count(t.People, "person", "people")}, net {Signed(t.NetHours)}h " +
                $"(billable {Signed(t.BillableDelta)}h{(t.PtoDelta != 0 ? $", PTO {Signed(t.PtoDelta)}h" : "")}). Nothing has changed yet. Summarize the draft for the user and ask them " +
                "to confirm. They can press Confirm on the card, or tell you to commit it with commit_time_changes.",
            DraftStatus.Committing => $"Draft {d.Id} is being committed right now. Check again with get_time_changes.",
            DraftStatus.Committed =>
                $"Committed {d.Id}: {Count(t.Changes, "change", "changes")} applied " +
                $"({(d.Channel == CommitChannel.Agent ? "committed by the agent" : "confirmed by the user on the card")})." +
                (d.RevertedBy is not null ? $" It has since been undone by {d.RevertedBy}." +
                                             (d.RedoneBy is not null ? $" Its changes were put back by {d.RedoneBy}." : "")
                 : d.UndoUntil is { } until ? $" Undo is available until {until.UtcDateTime:yyyy-MM-dd HH:mm} UTC with undo_time_changes."
                 : ""),
            DraftStatus.Stale =>
                $"Nothing was changed: Project Insight changed after draft {d.Id} was made ({string.Join(", ", d.StaleDays ?? new())}). " +
                "Read the current entries and draft the changes again.",
            DraftStatus.Failed when mayBeChanged =>
                $"Draft {d.Id} failed, and Project Insight may be partly changed." +
                (reverseFailed.Count > 0 ? $" {Count(reverseFailed.Count, "change", "changes")} could not be reversed." : "") +
                (string.IsNullOrWhiteSpace(d.Error) ? "" : $" {d.Error}"),
            DraftStatus.Failed =>
                $"Nothing was changed: draft {d.Id} failed and every change already made was reversed." +
                (string.IsNullOrWhiteSpace(d.Error) ? "" : $" {d.Error}") +
                " Tell the user what failed; draft the changes again if they still want them.",
            DraftStatus.Cancelled => $"Draft {d.Id} was cancelled. Nothing was changed. Draft again if the user still wants these changes.",
            DraftStatus.Expired => $"Draft {d.Id} expired without being confirmed. Nothing was changed. Draft the changes again if they are still wanted.",
            _ => $"Draft {d.Id} is {d.Status}."
        });
        sb.Append($"\nIntent: {d.Intent}");
        foreach (var r in d.Rows)
            sb.Append('\n').Append(Row(r, d, today));
        if (mayBeChanged)
        {
            sb.Append("\nCheck in Project Insight: ");
            sb.Append(toCheck.Count > 0
                ? string.Join("; ", toCheck.Select(r => $"change {r.Index + 1} ({Where(r, d, today)})"))
                : "the days named above");
            sb.Append(". Tell the user to check these entries in Project Insight. Don't draft these changes again " +
                      "until they have, or the time may be entered twice.");
        }
        return sb.ToString();
    }

    /// <summary>"You · Tue 27 Oct, entry te-1" (or "PTO pto-1"): the day(s) a row touches and, if known, its entry.</summary>
    private static string Where(DraftRow r, DraftView d, DateOnly today)
    {
        var who = d.Weeks.Any(w => w.UserId == r.UserId && w.IsCaller) ? "You" : r.UserName;
        var days = new[] { r.Before?.Date, r.After?.Date }.OfType<DateOnly>().Distinct().Order()
            .Select(date => Weeks.DayLabel(who, date, today));
        // As on the card: a PTO row is found by its PTO entry, never the time entry PI keeps for it.
        var (label, entry) = ChangeAction.IsPto(r.Action) || r.Kind == RowKind.Pto
            ? ("PTO", r.PtoEntryId ?? r.SavedId)
            : ("entry", r.SavedId ?? r.TimeEntryId);
        return string.Join(", ", days) + (entry is null ? "" : $", {label} {entry}");
    }

    private static string Row(DraftRow r, DraftView d, DateOnly today)
    {
        var v = (r.After ?? r.Before)!;
        var who = d.Weeks.Any(w => w.UserId == r.UserId && w.IsCaller) ? "You" : r.UserName;
        var pto = ChangeAction.IsPto(r.Action) || r.Kind == RowKind.Pto;
        // A PTO action reads like its time-entry twin for hours and moved-day logic.
        var action = r.Action switch
        {
            ChangeAction.CreatePto => ChangeAction.Create,
            ChangeAction.UpdatePto => ChangeAction.Update,
            ChangeAction.DeletePto => ChangeAction.Delete,
            var other => other
        };
        var hours = action switch
        {
            ChangeAction.Create => $"+{Weeks.FormatHours(r.After!.Hours)}h",
            ChangeAction.Delete => $"−{Weeks.FormatHours(r.Before!.Hours)}h",
            _ => $"{Weeks.FormatHours(r.Before!.Hours)}h → {Weeks.FormatHours(r.After!.Hours)}h"
        };
        var what = pto ? PtoLabel(v.TimeCodeName) : $"{v.ProjectName} › {v.TaskName}";
        var line = new StringBuilder(
            $"{r.Index + 1}. {r.Action} · {who} · {Weeks.ShortDate(v.Date, today)} · {what} · {hours}");
        if (v.Billable && !pto) line.Append(" (billable)");
        if (v.Description is { } desc) line.Append($" — \"{desc}\"");
        if (action == ChangeAction.Update && r is { Before: { } b, After: { } a })
        {
            if (b.Date != a.Date) line.Append($"; moved from {Weeks.ShortDate(b.Date, today)}");
            if (pto)
            {
                if (!TimeChangeResolver.SameId(b.TimeCodeId, a.TimeCodeId)) line.Append($"; was {PtoLabel(b.TimeCodeName)}");
            }
            else if (b.TaskId != a.TaskId) line.Append($"; was {b.ProjectName} › {b.TaskName}");
        }
        foreach (var w in r.Warnings) line.Append($" [warning: {w.Message}]");
        if (r.Outcome is { } outcome && outcome != RowOutcome.Applied)
            line.Append($" [{(outcome == RowOutcome.Unknown ? "no answer from Project Insight, may have been saved" : outcome.Replace('_', ' '))}" +
                        $"{(r.Error is null ? "" : ": " + r.Error)}]");
        return line.ToString();
    }

    /// <summary>"PTO · Vacation", or just "PTO" without a time code name, as on the card.</summary>
    private static string PtoLabel(string? timeCodeName) => string.IsNullOrWhiteSpace(timeCodeName) ? "PTO" : $"PTO · {timeCodeName}";

    private static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    private static string Signed(decimal h) => h > 0 ? "+" + Weeks.FormatHours(h) : h < 0 ? "−" + Weeks.FormatHours(-h) : "±0";
}
