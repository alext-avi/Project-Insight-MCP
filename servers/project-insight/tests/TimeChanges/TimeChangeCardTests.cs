using ProjectInsightMCP.TimeChanges;
using Xunit;

namespace ProjectInsightMCP.Tests.TimeChanges;

public class TimeChangeCardTests
{
    private static readonly string Html = TimeChangeCard.Html;

    [Fact]
    public void Card_is_embedded_and_self_contained()
    {
        Assert.StartsWith("<!doctype html>", Html, StringComparison.OrdinalIgnoreCase);
        foreach (var banned in new[]
                 {
                     "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "eval(", "new Function",
                     "fetch(", "XMLHttpRequest", "http://", "https://", "<link", "src=", "@import"
                 })
            Assert.DoesNotContain(banned, Html);
    }

    [Fact]
    public void Card_speaks_the_mcp_apps_protocol_and_calls_the_time_change_tools()
    {
        foreach (var expected in new[]
                 {
                     "ui/initialize", "ui/notifications/initialized", "ui/notifications/tool-result",
                     "ui/notifications/host-context-changed", "ui/notifications/size-changed", "ui/open-link",
                     "tools/call", "get_time_changes", "confirm_time_changes", "cancel_time_changes", "undo_time_changes",
                     "structuredContent", "confirmToken", "event.source !== window.parent"
                 })
            Assert.Contains(expected, Html);
    }

    [Fact]
    public void Card_reports_its_size_only_once_it_shows_the_draft_and_pins_the_page_to_that_height()
    {
        // Claude fixes the frame at the first height it sees, so the "Waiting for the draft" state must not report.
        Assert.Contains("if (!state.view && !state.error) return; // still waiting for the draft", Html);
        // A host can read the size from the page rather than the message, so the page's own height is the content's.
        Assert.Contains("const height = Math.ceil(app.getBoundingClientRect().height);", Html);
        Assert.Contains("document.documentElement.style.height = height + \"px\";", Html);
        // Browsers don't run animation frames in a hidden or offscreen frame, so the size isn't measured in one.
        Assert.DoesNotContain("requestAnimationFrame", Html);
        Assert.Contains("new ResizeObserver(() => reportSize()).observe(app);", Html);
        Assert.Contains("window.addEventListener(\"resize\"", Html);
        // A frame with no width or no layout yet: report nothing. At zero width the card wraps to a sliver thousands
        // of pixels tall, and a host that keeps the first height it hears would keep that.
        Assert.Contains("if (width <= 0) return;", Html);
        Assert.Contains("if (height <= 0) return;", Html);
        Assert.True(Html.IndexOf("if (width <= 0) return;") < Html.IndexOf("document.documentElement.style.height"));
        Assert.Contains("notify(\"ui/notifications/size-changed\", { width, height });", Html);
        Assert.DoesNotContain("{ height });", Html);
    }

    [Fact]
    public void Card_has_light_and_dark_tokens()
    {
        Assert.Contains(":root {", Html);
        Assert.Contains("@media (prefers-color-scheme: dark)", Html);
        Assert.Contains(":root:not([data-theme=\"light\"])", Html);
        Assert.Contains(":root[data-theme=\"dark\"]", Html);
    }

    [Fact]
    public void Card_words_undo_and_committed_bylines_from_the_receipt_fields()
    {
        Assert.Contains("undoOfCommittedAt", Html);
        Assert.Contains("confirmed by you", Html);
        Assert.Contains("committed by the agent", Html);
    }

    [Fact]
    public void Card_flags_unsure_failures_links_reverse_failed_entries_and_rereads_after_errors()
    {
        Assert.Contains("Failed · check Project Insight", Html);
        Assert.Contains("Failed · rolled back", Html);
        Assert.Contains("r.outcome === \"reverse_failed\"", Html);
        Assert.Contains("failedEntry(r, w)", Html);
        Assert.Contains("r.savedId || r.timeEntryId", Html);
        Assert.Contains("if (failed && id) refresh(id);", Html);
        Assert.Contains("failed = true;", Html);
        Assert.Contains("300000", Html);
        Assert.Contains("commit_time_changes", Html);
    }

    [Fact]
    public void Card_greys_an_undone_receipt_and_offers_to_draft_it_again()
    {
        Assert.Contains("Undone · back to how it was", Html);
        Assert.Contains("app.classList.toggle(\"spent\"", Html);
        Assert.Contains(".spent .row.chg", Html);
        Assert.Contains("act(\"undo_time_changes\", { receiptId: d.revertedBy })", Html);
        Assert.Contains("Draft a redo", Html);
        Assert.Contains("startsWith(\"Redo: \") ? \"redo\" : \"undo\"", Html);
    }

    [Fact]
    public void Card_draws_pi_avatars_and_project_colours_and_checks_them_first()
    {
        Assert.Contains("w.avatar", Html);
        Assert.Contains("look.photo && PHOTO.test(look.photo)", Html);
        Assert.Contains("HEX.test(look.background)", Html);
        Assert.Contains("swatch(v.projectColor)", Html);
        Assert.Contains("swatch(c.projectColor)", Html);
    }

    [Fact]
    public void Card_treats_an_unknown_outcome_like_a_failed_reversal()
    {
        Assert.Contains("d.outcomeUnknown", Html);
        Assert.Contains("unknown: \"", Html);
        Assert.Contains("r.outcome === \"unknown\"", Html);
        Assert.Contains(".st-unknown", Html);
    }

    [Fact]
    public void Card_shows_the_year_of_a_date_outside_this_year()
    {
        Assert.Contains("y !== new Date().getFullYear()", Html);
        Assert.Contains("{ year: \"numeric\" }", Html);
        // Every date on the card goes through day(): day lines, "week of", "moved to/from".
        Assert.Contains("\" · week of \" + day(", Html);
        Assert.Contains("\"moved to \" + day(", Html);
        Assert.Contains("\"moved from \" + day(", Html);
    }

    [Fact]
    public void Card_words_the_undo_button_by_the_receipts_kind()
    {
        Assert.Contains("const redo = !!d.undoOf && String(d.intent || \"\").startsWith(\"Undo: \");", Html);
        Assert.Contains("button(redo ? \"Draft a redo\" : \"Draft an undo\"", Html);
    }

    [Fact]
    public void Card_shows_a_redone_receipt_as_back_in_effect_with_no_button()
    {
        Assert.Contains("Redone · changes put back", Html);
        Assert.Contains("These changes were put back by a later change; undo that one to remove them again.", Html);
        Assert.Contains("d.status === \"committed\" && !!d.revertedBy && !d.redoneBy", Html);
        Assert.Contains("d.status === \"committed\" && d.revertedBy && d.redoneBy", Html);
    }

    [Fact]
    public void Card_opens_and_shows_only_https_links()
    {
        Assert.Contains("/^https:\\/\\//.test(url)", Html);
        Assert.Contains("if (!isHttps(url)) return;", Html);
        Assert.Contains("if (isHttps(w.timesheetUrl))", Html);
        Assert.Contains("if (w && isHttps(w.timesheetUrl))", Html);
        Assert.DoesNotContain("if (w.timesheetUrl)", Html);
    }

    [Fact]
    public void Card_labels_pto_rows()
    {
        Assert.Contains(".row.pto", Html);
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(Html, "--pto:").Count);
        // A PTO whose code couldn't be read (its person's PTO list was unreadable) is just "PTO", as in the text.
        Assert.Contains("return timeCodeName ? \"PTO · \" + timeCodeName : \"PTO\";", Html);
        Assert.DoesNotContain("time off", Html);
        Assert.Contains("\"PTO \" + (r.ptoEntryId || r.savedId)", Html);
        Assert.Contains("t.ptoDelta", Html);
        Assert.Contains("update_pto: \"update\"", Html);
    }

    [Fact]
    public void Card_row_delta_takes_off_the_hours_the_day_counted_for_the_row()
    {
        // A PTO whose linked entry was edited in PI counted that entry's hours in the day, not the PTO record's.
        // 0 means PI's search didn't list the linked entry: the PTO's hours are still what the row removes in PI.
        Assert.Contains("const counted = r.countedBeforeHours ? r.countedBeforeHours : (r.before ? r.before.hours : 0);", Html);
        Assert.Contains("const diff = (removing ? 0 : r.after.hours) - (adding ? 0 : counted);", Html);
    }

    [Fact]
    public void Card_compares_time_code_ids_ignoring_case_as_the_server_does()
    {
        // PI's ids are GUIDs; the server treats a code id in another case as the same code, so "was" must not show.
        Assert.Contains("function sameId(a, b)", Html);
        Assert.Contains("!sameId(r.before.timeCodeId, r.after.timeCodeId)", Html);
        Assert.DoesNotContain("r.before.timeCodeId !== r.after.timeCodeId", Html);
    }
}
