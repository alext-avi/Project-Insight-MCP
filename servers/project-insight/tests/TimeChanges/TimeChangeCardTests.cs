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
        Assert.Contains("if ((!state.view && !state.error) || state.reloading) return; // still waiting for the draft", Html);
        // A host can read the size from the page rather than the message, so the page's own height is the content's.
        Assert.Contains("const height = width > 0 ? Math.ceil(app.getBoundingClientRect().height) : 0;", Html);
        Assert.Contains("document.documentElement.style.height = height + \"px\";", Html);
        // Browsers don't run animation frames in a hidden or offscreen frame, so the size isn't measured in one.
        Assert.DoesNotContain("requestAnimationFrame", Html);
        Assert.Contains("new ResizeObserver(() => reportSize()).observe(app);", Html);
        Assert.Contains("window.addEventListener(\"resize\"", Html);
        Assert.Contains("notify(\"ui/notifications/size-changed\", { width, height });", Html);
    }

    [Fact]
    public void Card_holding_a_draft_always_reports_a_height_even_when_it_cannot_measure_one()
    {
        // #54: a frame kept display:none (or with no width) until the host hears a size measures 0. Saying nothing
        // then leaves the card hidden for good, and at zero width the measured height is a meaningless sliver.
        // So the card sends an estimate, and the real height once the frame is laid out.
        var unmeasurable = Html.IndexOf("if (width <= 0 || height <= 0) {", StringComparison.Ordinal);
        Assert.True(unmeasurable > 0);
        var estimate = Html.IndexOf("notify(\"ui/notifications/size-changed\", { height: estimate });", StringComparison.Ordinal);
        Assert.True(estimate > unmeasurable);
        // The estimate never pins the page's height: that is set from a real measurement only.
        Assert.True(estimate < Html.IndexOf("document.documentElement.style.height", StringComparison.Ordinal));
        Assert.Contains("function estimateHeight()", Html);
        Assert.DoesNotContain("if (height <= 0) return;", Html);
        Assert.DoesNotContain("if (width <= 0) return;", Html);
    }

    [Fact]
    public void Card_tells_the_model_what_its_buttons_did()
    {
        // #53: after Confirm on the card the model didn't know the changes were written.
        Assert.Contains("tellModel(textOf(result));", Html);
        Assert.Contains("request(\"ui/update-model-context\", { content: [{ type: \"text\", text: said }] })", Html);
        // Each update replaces the last, so each one carries the card's recent results, not just the latest: after
        // Confirm, Undo, Cancel the model must still know the Confirm committed.
        Assert.Contains("told.push(text);", Html);
        Assert.Contains("told.map((t) => \"- \" + t)", Html);
        // A Confirm that timed out but committed is told too, once the card re-reads the draft.
        Assert.Contains("if (view && view.draft && view.draft.status !== before) tellModel(textOf(result));", Html);
        // If the host refuses the update, the card says so rather than leaving the model silently uninformed.
        Assert.Contains(".then(() => settle(false), () => settle(true));", Html);
        // ...and only the newest update's answer counts, so an older one accepted late can't hide a newer refusal.
        Assert.Contains("if (n === tellCount && state.untold !== untold)", Html);
        Assert.Contains("The agent hasn't been told what this card did.", Html);
        // ...but never by speaking in the user's name: a receipt posted as the user's chat message was unexpected.
        Assert.DoesNotContain("ui/message", Html);
        // The 2026-01-26 spec defines no capability flag for it, so a host that takes it may not advertise it.
        Assert.DoesNotContain("hostCapabilities", Html);
    }

    [Fact]
    public void Card_reshown_without_structured_content_reads_its_draft_from_the_text()
    {
        // #53: hosts can re-show a card (a reloaded chat) with only the text, which names the draft.
        Assert.Contains("const id = draftIdIn(state.error || \"\");", Html);
        Assert.Contains("refresh(id, true).finally(() => { state.reloading = false; render(); });", Html);
        // A host that keeps the first height mustn't keep the text's while the draft loads.
        var reloading = Html.IndexOf("state.reloading = true;", StringComparison.Ordinal);
        Assert.True(reloading > 0);
        // ...and it is marked before the text is first drawn, since drawing reports the size.
        Assert.True(reloading < Html.IndexOf("render();", Html.IndexOf("state.error = textOf(result) || null;", StringComparison.Ordinal), StringComparison.Ordinal));
        // Only that re-read drops the message: after a failed button the error stays on the card.
        Assert.Contains("if (reshown) state.error = null;", Html);
        Assert.Contains("if (failed && id) refresh(id).then(", Html);
        // An undo draft's text names the receipt it reverses first; that is not the card's draft.
        Assert.Contains("const reverses = /reverses (d_[a-z0-9]{10})\\b/.exec(text);", Html);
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
        // Confirm only ever happens on the card, so its status pill says so.
        Assert.Contains("Committed · confirmed on the card", Html);
        Assert.DoesNotContain("confirmed in chat", Html);
    }

    [Fact]
    public void Card_flags_unsure_failures_links_reverse_failed_entries_and_rereads_after_errors()
    {
        Assert.Contains("Failed · check Project Insight", Html);
        Assert.Contains("Failed · rolled back", Html);
        Assert.Contains("r.outcome === \"reverse_failed\"", Html);
        Assert.Contains("failedEntry(r, w)", Html);
        Assert.Contains("r.savedId || r.timeEntryId", Html);
        Assert.Contains("if (failed && id) refresh(id).then(", Html);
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

    [Fact]
    public void Card_reports_once_how_it_settled_after_initialized()
    {
        // Nothing of how a host draws the card reaches the server, so the card says it. One report per card when it
        // settles (the server's rate limit is shared by every claude.ai user), carrying the whole trail.
        Assert.Contains("name: \"report_card_status\"", Html);
        foreach (var stage in new[] { "report(noResultSent ? \"late-shown\" : \"shown\")", "report(trail.result ? \"not-sized\" : \"no-result\")", "report(\"error\")" })
            Assert.Contains(stage, Html);
        Assert.Contains("if (sent >= 3) return;", Html);
        // Sent only once initialized (a host may refuse an app's requests before then), and described then.
        Assert.Contains("initialized.then(() => {", Html);
        Assert.True(Html.IndexOf("notify(\"ui/notifications/initialized\", {});", StringComparison.Ordinal)
            < Html.IndexOf("markInitialized();", StringComparison.Ordinal));
        // The settle timer starts when the script does, not after a handshake that can take 60 s.
        Assert.True(Html.IndexOf("}, 20000);", StringComparison.Ordinal) < Html.IndexOf("async function start()", StringComparison.Ordinal));
        // Fire and forget with one retry: a host that refuses the call changes nothing on the card.
        Assert.Contains(".catch(() => { if (retry) setTimeout(() => deliver(args, false), 5000); });", Html);
        Assert.Contains("window.addEventListener(\"unhandledrejection\"", Html);
    }
}
