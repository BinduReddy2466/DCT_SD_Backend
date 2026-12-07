// Wires the Manual Validation list page's search form validation.
(function () {
  'use strict';

  var LIVE_REFRESH_INTERVAL_MS = 20000;

  // Re-initializes Bootstrap tooltips for a results container's own [data-bs-toggle="tooltip"]
  // elements (Manual Validation's truncated Entry Number column) - list-page.js's own swapResults()
  // already does this for every manual search/pagination/page-size click, but that helper is
  // private to its own IIFE (this file deliberately never touches list-page.js - see the Clear-
  // button-fix comment below), so the auto-refresh added further down needs its own copy to keep
  // tooltips working on rows it swaps in.
  function reinitTooltips(container) {
    if (!window.bootstrap) return;
    container.querySelectorAll('[data-bs-toggle="tooltip"]').forEach(function (el) {
      var existing = window.bootstrap.Tooltip.getInstance(el);
      if (existing) existing.dispose();
      new window.bootstrap.Tooltip(el);
    });
  }

  document.addEventListener('DOMContentLoaded', function () {
    // Entry Number is a mandatory search criterion (unlike Registry of Deeds/Date From/Date To,
    // which stay optional) - block Search until it's provided, without touching list-page.js
    // (shared by every other list/search screen). Registered on document with capture:true so
    // this runs - and can veto the event via stopPropagation() - before list-page.js's own
    // submit listener on this same form fires, regardless of which script tag happens to load
    // first. The Clear button is unaffected: list-page.js's handler for it calls submitForm()
    // directly, never through a "submit" event.
    var form = document.querySelector('[data-list-page-form="manual-validation-results"]');
    if (form) {
      document.addEventListener('submit', function (e) {
        if (e.target !== form) return;

        var entryNumber = document.getElementById('EntryNumbersCsv');
        if (!entryNumber || !entryNumber.value.trim()) {
          e.preventDefault();
          e.stopPropagation();
          if (window.showToast) window.showToast('Entry Number is required.', 'default');
        }
      }, true);
    }

    // Clear button fix: Index.cshtml echoes the current search's query-string values back into
    // each filter field's value="..." attribute, so a reload/shared link keeps showing what was
    // last searched. That also becomes each field's HTML "default" value though, and
    // list-page.js's shared Clear handler just calls form.reset() - which restores every field to
    // its HTML-parsed default, i.e. right back to whatever was last searched, not blank, whenever
    // the page had been loaded/reloaded with search criteria already in the URL (which is exactly
    // what happens after a normal search, since that same list-page.js pushes the query string
    // into the address bar). Resetting each field's defaultValue/defaultSelected once here - without
    // touching list-page.js itself, which many other pages share - makes form.reset() naturally
    // land on blank from here on, same as a freshly-loaded page with no criteria.
    if (form) {
      var entryNumberField = document.getElementById('EntryNumbersCsv');
      var dateFromField = document.getElementById('DateFrom');
      var dateToField = document.getElementById('DateTo');
      var rdCodeField = document.getElementById('RdCode');

      if (entryNumberField) entryNumberField.defaultValue = '';
      if (dateFromField) dateFromField.defaultValue = '';
      if (dateToField) dateToField.defaultValue = '';
      if (rdCodeField) {
        Array.prototype.forEach.call(rdCodeField.options, function (opt) {
          opt.defaultSelected = opt.value === '';
        });
      }
    }

    // Auto-refresh (client requirement, 2026-12-07: "After redirection [from Mark Ready for
    // Migration], the list should automatically refresh to reflect the updated records without
    // requiring the user to manually reload the page") - Mark Ready for Migration's own background
    // processing (ManualValidationService.ProcessReadyForMigrationBatchAsync) runs independently of
    // the redirect itself (see ManualValidationController.ReadyForMigration, which redirects as
    // soon as the batch is queued, not once it finishes), so a record the user just submitted can
    // still be on-screen for a while after landing back here. Same polling approach Dashboard
    // already uses for the identical "without requiring the user to refresh the page" requirement
    // (no SignalR/WebSockets anywhere in this app) - re-fetches the exact page/filter currently on
    // screen through the same Results endpoint list-page.js itself uses (form's own action +
    // window.location.search, which list-page.js keeps in sync via pushState), skipping a tick
    // entirely whenever a manual search/pagination/page-size click is already in flight (aria-busy,
    // set by list-page.js's own fetchAndSwap on this same container) rather than racing it.
    var resultsContainer = document.getElementById('manual-validation-results');
    var resultsUrl = form ? form.getAttribute('action') : null;
    if (form && resultsContainer && resultsUrl) {
      setInterval(function () {
        if (resultsContainer.getAttribute('aria-busy') === 'true') return;

        fetch(resultsUrl + window.location.search, { headers: { 'X-Requested-With': 'XMLHttpRequest' } })
          .then(function (r) { return r.ok ? r.text() : null; })
          .then(function (html) {
            if (html === null) return;
            resultsContainer.innerHTML = html;
            reinitTooltips(resultsContainer);
          })
          .catch(function () { /* a failed background refresh is silent - the user's last-loaded data just stays on screen */ });
      }, LIVE_REFRESH_INTERVAL_MS);
    }
  });
})();
