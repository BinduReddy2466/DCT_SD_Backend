// Shared Date From / Date To dependency rule, applied generically to every date-range pair in
// the app - no per-page wiring needed. A pair is any <form> containing exactly two
// <input type="date"> elements in From-then-To DOM order (every screen already renders them
// that way: Fetch History, Root Source Path Update History, Manual Validation, Empty Folders,
// Failed Extraction, Migration Monitoring, User Management, Reports).
//
// Selecting Date From sets Date To's `min` (the browser's native date picker then disables/
// greys out anything earlier); selecting Date To sets Date From's `max` the same way. The same
// date is always valid (min == max is not an empty range). Neither field's chosen VALUE is ever
// silently overwritten - only the allowed range changes, so native HTML5 validation covers a
// value that becomes stale without this script rewriting anything the user picked.
//
// Both fields are also always capped at today - computed fresh on every sync so a page left open
// across midnight still re-caps correctly - so neither field's native date picker ever offers a
// future date, and a future date typed in manually marks the field :invalid, which blocks native
// form submission (same mechanism this file already relies on for the From/To ordering above).
// "Today" here means the SERVER's own calendar date, not the viewer's device clock - consistent
// with Helpers/DateRangeFilter.cs's StartOfDayUtc/EndOfDayExclusive (server-local, not UTC, not a
// hardcoded zone - see Helpers/DisplayTime.cs) and with wwwroot/js/server-time.js's clock, both of
// which deliberately never trust the browser's own timezone/clock. The server's current UTC
// offset is embedded on <body data-server-utc-offset-minutes> by _Layout.cshtml on every page
// load; shifting by that offset and reading the UTC calendar components back out (same technique
// server-time.js uses) avoids ever double-applying the viewer's own local offset on top.
//
// Works for both static forms (present at page load) and forms whose date fields are injected
// later via AJAX (Reports' filter fields swap inside the one #reportForm when Report Type
// changes) via a MutationObserver - each pair is (re)wired the moment it appears, keyed off the
// input elements themselves rather than the form, since the form itself is often not replaced,
// only its contents are.
(function () {
  'use strict';

  function todayStr() {
    var raw = document.body ? document.body.getAttribute('data-server-utc-offset-minutes') : null;
    var offsetMinutes = raw === null ? NaN : parseInt(raw, 10);
    if (isNaN(offsetMinutes)) offsetMinutes = 0;

    // Same technique as wwwroot/js/server-time.js's formatWithServerOffset: shift the current
    // instant by the server's own UTC offset, then read the calendar date back out using the
    // getUTC*() accessors, so the viewer's own browser/OS timezone is never applied on top.
    var shifted = new Date(Date.now() + offsetMinutes * 60000);
    var mm = String(shifted.getUTCMonth() + 1).padStart(2, '0');
    var dd = String(shifted.getUTCDate()).padStart(2, '0');
    return shifted.getUTCFullYear() + '-' + mm + '-' + dd;
  }

  function wirePair(fromInput, toInput) {
    // These inputs render value="@q[...]" from the current querystring, so a page reload, a
    // bookmarked/shared URL, or any other full load that arrives with DateFrom/DateTo already
    // applied starts with a non-blank `value` CONTENT ATTRIBUTE - which is also the field's
    // defaultValue. The native reset algorithm restores each field to ITS OWN defaultValue, not
    // to blank, so without this override form.reset() (every page's Clear button) would silently
    // restore the page's original filter instead of clearing it - confirmed live: Clear produced
    // no change at all and the resulting search request still carried the original dates.
    //
    // Overriding defaultValue alone is not enough: as long as the field has never been touched
    // (its "dirty value flag" is still false, true for both fields right after page load), the
    // value IDL attribute tracks the content attribute live, so setting defaultValue would also
    // retroactively blank out whatever date the page just loaded with - confirmed live, caught
    // before shipping. Re-assigning .value back to itself immediately after sets that dirty flag,
    // decoupling the two, so the current display is completely unaffected and only a FUTURE
    // form.reset() call (which always re-reads the content attribute regardless of the dirty
    // flag) targets the new, blank default.
    var originalFromValue = fromInput.value;
    var originalToValue = toInput.value;
    fromInput.defaultValue = '';
    toInput.defaultValue = '';
    fromInput.value = originalFromValue;
    toInput.value = originalToValue;

    function syncMinMax() {
      var today = todayStr();

      if (fromInput.value) {
        toInput.min = fromInput.value;
      } else {
        toInput.removeAttribute('min');
      }
      // Date To can never be in the future.
      toInput.max = today;

      // Date From can never be in the future, and never later than Date To when it's set.
      fromInput.max = toInput.value || today;
    }

    fromInput.addEventListener('change', syncMinMax);
    toInput.addEventListener('change', syncMinMax);

    // form.reset() (used by every page's Clear button) resets values without firing 'change' on
    // the fields it resets, so the min/max this script set would otherwise survive a Clear and
    // incorrectly restrict the very next selection. Re-running the same sync (rather than just
    // clearing the attributes) keeps both fields capped at today even right after a Clear.
    //
    // The 'reset' event fires BEFORE the browser actually clears the fields' values (HTML Living
    // Standard 4.10.23 "Resetting a form": the event is cancelable and the reset algorithm only
    // runs afterward, if the event wasn't canceled) - so reading fromInput.value/toInput.value
    // synchronously here would still see the OLD, pre-clear values, and recompute min/max from
    // them instead of resetting to "no constraint, capped at today". Deferring one tick lets the
    // native reset finish first, so this reads the already-cleared values.
    var form = fromInput.form;
    if (form) {
      form.addEventListener('reset', function () {
        setTimeout(syncMinMax, 0);
      });
    }

    syncMinMax();
  }

  function wireForm(form) {
    var dateInputs = form.querySelectorAll('input[type="date"]');
    if (dateInputs.length !== 2) return;
    var fromInput = dateInputs[0];
    var toInput = dateInputs[1];
    if (fromInput.dataset.dateRangeWired === 'true') return;
    fromInput.dataset.dateRangeWired = 'true';
    toInput.dataset.dateRangeWired = 'true';
    wirePair(fromInput, toInput);
  }

  function scan(node) {
    if (!node || node.nodeType !== 1) return;
    if (node.tagName === 'FORM') {
      wireForm(node);
      return;
    }
    if (node.querySelectorAll) {
      node.querySelectorAll('form').forEach(wireForm);
    }
    if (node.closest) {
      var enclosingForm = node.closest('form');
      if (enclosingForm) wireForm(enclosingForm);
    }
  }

  document.addEventListener('DOMContentLoaded', function () {
    document.querySelectorAll('form').forEach(wireForm);

    var observer = new MutationObserver(function (mutations) {
      mutations.forEach(function (mutation) {
        mutation.addedNodes.forEach(scan);
      });
    });
    observer.observe(document.body, { childList: true, subtree: true });
  });
})();
