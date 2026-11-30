// The "Browse Folder" button opens the shared #ajaxModal via modal-loader.js's generic
// data-modal-url mechanism, loading RdConfigController.BrowseFolders (a server-side directory
// listing of this machine's mapped/shared network drives - never local/fixed drives - drilling
// down like a native folder picker; see IRemoteFolderBrowserService). Every path the modal shows
// or hands back, from the drive list down through every subfolder, is already resolved to its
// UNC form server-side, so "Select This Folder" below always copies a UNC path, never a
// drive-letter one. This exists because browsers deliberately never expose a real filesystem
// path from the client-side File System Access API - only ever a folder *name* - which cannot
// work as an actual scan root for the backend's fetch process. Clicking a folder/the "Up" link
// re-fetches this same partial into the modal (event delegation on #ajaxModalContent, since
// content swapped in via innerHTML never re-runs inline scripts). "Select This Folder" copies the
// modal's current path into the Root Source Path field and closes the modal; Cancel/dismissing
// the modal leaves the field untouched.
(function () {
  'use strict';

  document.addEventListener('DOMContentLoaded', function () {
    // Disabled-Start-Fetching tooltip: a plain title attribute can't be styled (native browser
    // tooltip), so it's a Bootstrap tooltip instead - same pattern as migration-details.js.
    // Only present when the Root Source Path isn't configured (see Index.cshtml).
    var startFetchTooltipWrapper = document.getElementById('startFetchTooltipWrapper');
    if (window.bootstrap && startFetchTooltipWrapper && startFetchTooltipWrapper.getAttribute('data-bs-toggle') === 'tooltip') {
      new window.bootstrap.Tooltip(startFetchTooltipWrapper);
    }

    // Root Source Path Update History: Date From/To mutually constrain each other so the user
    // can never pick an invalid (From > To) range in the first place.
    var rootDateFrom = document.getElementById('rootDateFrom');
    var rootDateTo = document.getElementById('rootDateTo');
    if (rootDateFrom && rootDateTo) {
      rootDateFrom.addEventListener('change', function () {
        rootDateTo.min = rootDateFrom.value || '';
      });
      rootDateTo.addEventListener('change', function () {
        rootDateFrom.max = rootDateTo.value || '';
      });
    }

    // Root Source Path Update History: block Search when no criterion is set, without touching
    // list-page.js (shared by every other list/search screen) or this form's own Clear button
    // (which calls submitForm() directly, never through a "submit" event, so it's unaffected).
    // Registered on document with capture:true so this runs - and can veto the event via
    // stopPropagation() - before list-page.js's own submit listener on this same form fires,
    // regardless of which script tag happens to load first.
    var rootHistoryForm = document.querySelector('[data-list-page-form="root-history-results"]');
    if (rootHistoryForm) {
      document.addEventListener('submit', function (e) {
        if (e.target !== rootHistoryForm) return;

        var rootModifiedBy = document.getElementById('rootModifiedBy');
        var hasCriteria = (rootDateFrom && rootDateFrom.value)
          || (rootDateTo && rootDateTo.value)
          || (rootModifiedBy && rootModifiedBy.value.trim());

        if (!hasCriteria) {
          e.preventDefault();
          e.stopPropagation();
          if (window.showToast) window.showToast('At least one search criterion is required.', 'default');
        }
      }, true);
    }

    // Fetch History: same rule, same technique - but this form is also submitted
    // programmatically (refreshFetchHistory(), via form.requestSubmit() with no argument) right
    // after a Start Fetching run completes, to reload the table with no criteria at all. A real
    // Search-button click sets SubmitEvent.submitter to that button; requestSubmit() with no
    // argument leaves it null - so only a genuine user click is validated, and the post-fetch
    // auto-refresh is untouched.
    var fetchHistoryForm = document.querySelector('[data-list-page-form="fetch-history-results"]');
    if (fetchHistoryForm) {
      document.addEventListener('submit', function (e) {
        if (e.target !== fetchHistoryForm || !e.submitter) return;

        var fetchDateFrom = document.getElementById('fetchDateFrom');
        var fetchDateTo = document.getElementById('fetchDateTo');
        var fetchExecutedBy = document.getElementById('fetchExecutedBy');
        var hasCriteria = (fetchDateFrom && fetchDateFrom.value)
          || (fetchDateTo && fetchDateTo.value)
          || (fetchExecutedBy && fetchExecutedBy.value.trim());

        if (!hasCriteria) {
          e.preventDefault();
          e.stopPropagation();
          if (window.showToast) window.showToast('At least one search criterion is required.', 'default');
        }
      }, true);
    }

    // Root Source Path Configuration: block the Update confirm dialog (data-confirm-message on
    // this form, handled by confirm-dialog.js) when a mandatory field is empty - without this,
    // the "Are you sure...?" popup appeared regardless of whether the fields were even fillable,
    // before the server ever got a chance to validate. Same document-capture veto technique as
    // the two search forms above: stopPropagation() during the capture phase stops the event
    // from ever reaching confirm-dialog.js's own (bubble-phase) listener on document, so neither
    // that modal nor the actual POST happens until every required field is filled in. Messages
    // are written directly into the existing asp-validation-for spans - no popup/alert/toast.
    var updateRootPathForm = document.getElementById('updateRootPathForm');
    if (updateRootPathForm) {
      var rootPathErrorEl = document.querySelector('[data-valmsg-for="RootPathForm.RootPath"]');
      var remarksErrorEl = document.querySelector('[data-valmsg-for="RootPathForm.Remarks"]');

      // Auto-dismiss, 4 seconds (client requirement, 2026-11-30 - same duration as toast.js's
      // validation-style messages), for these two inline asp-validation-for spans - these are
      // deliberately NOT toasts (see the comment above this block: "Messages are written
      // directly into the existing asp-validation-for spans - no popup/alert/toast"), so
      // toast.js's own fix never reaches them; this is the equivalent fix for that different
      // mechanism. Covers both paths that can populate one of these spans: setFieldError below
      // (the client-side "required" checks on submit) and a message the SERVER already rendered
      // into the span on page load (e.g. RdConfigController.UpdateRootPath's "The selected Root
      // Source Path is the same as the current configuration..." re-render) - see the
      // DOMContentLoaded check further down for the latter. Never removes/disables the message
      // itself or the validation it represents - only clears its text after the timer, exactly
      // like a toast's own auto-dismiss; resubmitting still re-shows it immediately if the field
      // is still invalid.
      var fieldErrorTimers = new WeakMap();
      var scheduleFieldErrorAutoClear = function (el) {
        if (!el) return;
        var existing = fieldErrorTimers.get(el);
        if (existing) clearTimeout(existing);
        fieldErrorTimers.set(el, setTimeout(function () {
          el.textContent = '';
          el.classList.remove('field-validation-error');
          el.classList.add('field-validation-valid');
        }, 4000));
      };

      var setFieldError = function (el, message) {
        if (!el) return;
        el.textContent = message || '';
        el.classList.toggle('field-validation-error', !!message);
        el.classList.toggle('field-validation-valid', !message);
        if (message) scheduleFieldErrorAutoClear(el);
      };

      // Server-rendered error already present when this page loaded (a full-page re-render from
      // RdConfigController.UpdateRootPath, not a client-side check) - never auto-dismissed until
      // now. setFieldError isn't involved here since Razor's asp-validation-for tag helper wrote
      // this text directly into the span before any JS ran.
      [rootPathErrorEl, remarksErrorEl].forEach(function (el) {
        if (el && el.textContent.trim().length > 0) scheduleFieldErrorAutoClear(el);
      });

      document.addEventListener('submit', function (e) {
        if (e.target !== updateRootPathForm) return;

        var rootPathValue = (document.getElementById('rootPathHiddenInput') || {}).value || '';
        var remarksValue = (document.getElementById('remarksField') || {}).value || '';

        var rootPathMissing = rootPathValue.trim().length === 0;
        var remarksMissing = remarksValue.trim().length === 0;

        setFieldError(rootPathErrorEl, rootPathMissing ? 'Root Source Path is required.' : '');
        setFieldError(remarksErrorEl, remarksMissing ? 'Remarks is required.' : '');

        if (rootPathMissing || remarksMissing) {
          e.preventDefault();
          e.stopPropagation();
          return;
        }

        // Selected path unchanged from the actual currently-configured path (data-current-path,
        // set once server-side from Model.CurrentPath - NOT the form's own current value/
        // defaultValue, which already gets overwritten with whatever was just submitted on a
        // validation-failure re-render, so it can't reliably tell "still the old path" apart from
        // "resubmitting the same new path after fixing an unrelated error") - skip the "Are you
        // sure...?" popup entirely in that case and let this submit through as an ordinary POST.
        // The server already detects this same condition and responds with the inline "No changes
        // have been made." message, with no save and no history record - this only controls
        // whether the confirm popup shows first, nothing about what happens once the request
        // lands server-side. Setting data-confirmed is confirm-dialog.js's own existing bypass
        // flag (it uses the same flag, the same way, right before letting its own "Yes" click
        // through) - reusing it here means confirm-dialog.js's listener sees this form as
        // "already confirmed" and does nothing, rather than needing a second veto mechanism. A
        // real path change leaves this flag unset, so confirm-dialog.js's popup still appears
        // exactly as before.
        var currentConfiguredPath = updateRootPathForm.getAttribute('data-current-path') || '';
        if (rootPathValue.trim().toLowerCase() === currentConfiguredPath.trim().toLowerCase()) {
          updateRootPathForm.dataset.confirmed = 'true';
        }
      }, true);

      // A Browse selection writes the newly picked path straight into rootPathField/
      // rootPathHiddenInput (see the #browseFolderSelectBtn handler below) well before Update is
      // even clicked, so it must be treated as a pending/uncommitted value until the confirm
      // dialog's "Yes" actually submits this form. confirm-dialog.js (shared by other forms too,
      // so left untouched) only ever intercepts submit - it has no "restore on cancel" concept -
      // so clicking "No" (or dismissing via backdrop/Esc) left the newly browsed path visibly
      // displayed. #confirmDialog is shared app-wide, but this is the only form on this page that
      // uses it, so reacting to its hidden.bs.modal here only ever concerns this form. By the time
      // this fires for a real "Yes", confirm-dialog.js has already synchronously set
      // data-confirmed="true" (its hide() call starts the close, but hidden.bs.modal itself only
      // fires once that finishes) - so only a dismissal that was never confirmed reaches the reset
      // below, restoring exactly the path that was configured before this Browse selection.
      var confirmDialogEl = document.getElementById('confirmDialog');
      if (confirmDialogEl) {
        confirmDialogEl.addEventListener('hidden.bs.modal', function () {
          if (updateRootPathForm.dataset.confirmed === 'true') return;

          var currentConfiguredPath = updateRootPathForm.getAttribute('data-current-path') || '';
          var rootPathField = document.getElementById('rootPathField');
          var rootPathHiddenInput = document.getElementById('rootPathHiddenInput');
          if (rootPathField) rootPathField.value = currentConfiguredPath;
          if (rootPathHiddenInput) rootPathHiddenInput.value = currentConfiguredPath;
        });
      }
    }

    var contentEl = document.getElementById('ajaxModalContent');
    if (!contentEl) return;

    contentEl.addEventListener('click', function (e) {
      var selectBtn = e.target.closest('#browseFolderSelectBtn');
      if (!selectBtn || selectBtn.disabled) return;

      var currentPathEl = document.getElementById('browseFolderCurrentPath');
      var path = currentPathEl ? currentPathEl.getAttribute('data-current-path') : null;
      if (!path) return;

      document.getElementById('rootPathField').value = path;
      document.getElementById('rootPathHiddenInput').value = path;

      var modalEl = document.getElementById('ajaxModal');
      if (modalEl && window.bootstrap) {
        var modal = bootstrap.Modal.getInstance(modalEl);
        if (modal) modal.hide();
      }
    });

    initStartFetching();
  });

  // Drives "Start Fetching": confirms, then POSTs /RdConfig/StartFetchStream and reads the
  // response body as a live Server-Sent Events stream (fetch() + a ReadableStream reader, since
  // the browser's native EventSource can only ever issue a GET, not this POST). Each SSE
  // message is parsed independently as it arrives and reflected in the UI immediately - nothing
  // here waits for the run to finish, and the page is never reloaded. There's no separate
  // progress panel: live progress is shown as one extra row prepended to the existing Fetch
  // History table itself, which the final refreshFetchHistory() call then replaces with the
  // real persisted row once the run ends.
  function initStartFetching() {
    var startBtn = document.getElementById('startFetchBtn');
    if (!startBtn) return;

    var tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
    var token = tokenInput ? tokenInput.value : '';
    var currentUsername = startBtn.getAttribute('data-current-username') || '';

    var confirmModalEl = document.getElementById('confirmDialog');
    var confirmModal = confirmModalEl && window.bootstrap ? bootstrap.Modal.getOrCreateInstance(confirmModalEl) : null;

    // progressTotal/progressDone drive the Progress cell directly from real SSE data
    // (folder_inventory's to_process, then one increment per folder_result) - never a timer.
    var progressTotal = null;
    var progressDone = 0;
    var stopStream = false;
    var liveRow = null;

    function pick(obj, keys) {
      for (var i = 0; i < keys.length; i++) {
        var v = obj[keys[i]];
        if (v !== undefined && v !== null) return v;
      }
      return undefined;
    }

    // The server's own local time (whatever timezone that machine is configured with), matching
    // every server-rendered timestamp on this same table (see server-time.js /
    // DisplayTime.ToLocalDisplay()), so this optimistic live row never disagrees with what the
    // row shows once the page reloads.
    function formatNow(date) {
      return window.formatServerClock ? window.formatServerClock(date) : date.toLocaleString();
    }

    function getHistoryTbody() {
      var container = document.getElementById('fetch-history-results');
      return container ? container.querySelector('tbody') : null;
    }

    // Prepends one live row - matching _FetchHistoryResults.cshtml's 9 columns exactly (Fetch
    // Date and Time, Fetch Completion Date and Time, Fetch Run Time, Fetch Progress, Fetch
    // Status, Executed By, Failure Reason, Source Path, Action) - to the existing Fetch History
    // table, removing its "No fetch history found." empty state if present. Failure Reason and
    // Action stay blank while ongoing (no failure to report yet, no persisted row to link to).
    // Cell references are grabbed once here rather than re-queried by id, since this row (unlike
    // the rest of the table) is never re-rendered by the server while the fetch runs.
    function createLiveRow() {
      var tbody = getHistoryTbody();
      if (!tbody) return null;

      var emptyRow = tbody.querySelector('tr td[colspan]');
      if (emptyRow) emptyRow.closest('tr').remove();

      var row = document.createElement('tr');
      row.innerHTML =
        '<td class="font-monospace small"></td>' +
        '<td class="font-monospace small">—</td>' +
        '<td>—</td>' +
        '<td data-cell="progress">0 / —</td>' +
        '<td data-cell="status"><span class="badge badge-info">Starting…</span></td>' +
        '<td><span class="chip-mono"></span></td>' +
        '<td class="small">—</td>' +
        '<td class="font-monospace small"></td>' +
        '<td></td>';

      var cells = row.querySelectorAll('td');
      cells[0].textContent = formatNow(new Date());
      cells[5].querySelector('.chip-mono').textContent = currentUsername;
      cells[7].textContent = (document.getElementById('rootPathField') || {}).value || '';

      tbody.insertBefore(row, tbody.firstChild);
      return { root: row, progress: cells[3], status: cells[4] };
    }

    function setStatus(html) {
      if (liveRow) liveRow.status.innerHTML = html;
    }

    function setProgress(text) {
      if (liveRow) liveRow.progress.textContent = text;
    }

    function updateProgressCell(done, total) {
      setProgress(done + ' / ' + (total === null ? '—' : total));
    }

    function markRunFailed(message) {
      setStatus('<span class="badge badge-err">Failed</span>' +
        (message ? '<div class="text-muted" style="font-size: 11px;">' + escapeHtml(message) + '</div>' : ''));
      stopStream = true;
    }

    function escapeHtml(text) {
      var div = document.createElement('div');
      div.textContent = text;
      return div.innerHTML;
    }

    function resetLiveState() {
      progressTotal = null;
      progressDone = 0;
      stopStream = false;
      liveRow = createLiveRow();
    }

    function handleConnectivityCheck(payload) {
      var ok = pick(payload, ['ok']);
      var message = pick(payload, ['message', 'status', 'detail']);

      if (ok === false) {
        // Per the integration contract: a failed connectivity check is the only event sent - no
        // run is actually started - so this must be shown as a stopped/failed attempt, not left
        // looking like a run that's still in progress.
        if (message === undefined) {
          var problems = ['database', 'llm', 'root_path'].filter(function (key) { return payload[key] === false; });
          message = problems.length
            ? 'Connectivity issue: ' + problems.join(', ') + ' not reachable.'
            : 'Connectivity issue detected.';
        }
        markRunFailed(message);
        return;
      }

      setStatus('<span class="badge badge-info">Ongoing Fetching</span>');
    }

    function handleFolderInventory(payload) {
      var toProcess = pick(payload, ['to_process', 'toProcess', 'folders_to_process', 'foldersToProcess']);
      progressTotal = Number(toProcess) || 0;
      progressDone = 0;
      updateProgressCell(0, progressTotal);
    }

    function handleFolderResult() {
      // Live, one increment per folder_result - never wait for run_complete to move this. Per-
      // folder detail (path/RD/failure reason) isn't shown live here; it's recorded server-side
      // into Failed Extraction regardless, and viewable afterward via the row's own "View" button.
      progressDone++;
      updateProgressCell(progressDone, progressTotal);
    }

    function handleSystemError(payload) {
      // "message" is the human-readable one in the real payload (e.g. "Stopping fetch run - llm
      // became unavailable"); "reason"/"system" are shorter machine-ish fields - prefer message.
      var message = pick(payload, ['message', 'reason', 'detail']) || 'The fetch service reported a system error.';
      // The server is stopping the run - show it as Failed now rather than waiting for a
      // run_complete that may never arrive, while preserving whatever progress was already made.
      markRunFailed(message);
    }

    function handleRunComplete(payload) {
      var status = String(pick(payload, ['status']) || '');
      var isFailed = status.toLowerCase().indexOf('fail') !== -1;
      var processedCount = pick(payload, ['processed_count', 'processedCount']);
      var totalCount = pick(payload, ['total_count', 'totalCount']);

      // run_complete's own counts are authoritative for the final state, superseding the
      // running tally kept from individual folder_result events.
      updateProgressCell(processedCount !== undefined ? processedCount : progressDone, totalCount !== undefined ? totalCount : progressTotal);
      setStatus('<span class="badge badge-' + (isFailed ? 'err' : 'ok') + '">' + (isFailed ? 'Failed' : 'Completed') + '</span>');

      stopStream = true;
    }

    function refreshFetchHistory() {
      var form = document.querySelector('[data-list-page-form="fetch-history-results"]');
      if (form && form.requestSubmit) form.requestSubmit();
    }

    function dispatchEvent(eventName, payload) {
      switch (eventName) {
        case 'connectivity_check': handleConnectivityCheck(payload); break;
        case 'folder_inventory': handleFolderInventory(payload); break;
        case 'folder_result': handleFolderResult(payload); break;
        case 'system_error': handleSystemError(payload); break;
        case 'run_complete': handleRunComplete(payload); break;
        default: break; // Unknown/future event kind - ignore rather than fail the whole stream.
      }
    }

    // Splits accumulated text on the SSE record separator (a blank line) and parses each
    // record's "event:"/"data:" lines independently, per the integration requirement. The
    // event's kind is read from the "event:" line when present, falling back to a type/event
    // field inside the JSON body itself since the exact wire format isn't documented beyond the
    // five named events.
    function processBuffer(buffer, isFinal) {
      var records = buffer.split(/\r?\n\r?\n/);
      var remainder = isFinal ? '' : records.pop();

      records.forEach(function (record) {
        if (!record.trim()) return;

        var eventName = null;
        var dataLines = [];
        record.split(/\r?\n/).forEach(function (line) {
          if (line.indexOf('event:') === 0) {
            eventName = line.slice('event:'.length).trim();
          } else if (line.indexOf('data:') === 0) {
            dataLines.push(line.slice('data:'.length).trim());
          }
        });

        var raw = dataLines.join('\n');
        if (!raw) return;

        var payload;
        try {
          payload = JSON.parse(raw);
        } catch (err) {
          return; // Not JSON (or a partial record) - skip it rather than throw.
        }

        if (!eventName) {
          eventName = pick(payload, ['event', 'type', 'event_type', 'kind']);
        }
        if (eventName) dispatchEvent(eventName, payload);
      });

      return remainder;
    }

    function beginFetch() {
      startBtn.disabled = true;
      resetLiveState();

      // The Root Source Path the fetch actually runs against is whatever the RD Configuration
      // UI currently shows in this field - never a hardcoded value - so it's read fresh at
      // click time, not cached from page load. Server-side, StartFetchStream passes this
      // straight through as /fetch/start's "path" field.
      var rootPathField = document.getElementById('rootPathField');
      var rootPath = rootPathField ? rootPathField.value : '';

      fetch('/RdConfig/StartFetchStream', {
        method: 'POST',
        body: new URLSearchParams({ __RequestVerificationToken: token, rootPath: rootPath }),
        headers: { 'X-Requested-With': 'XMLHttpRequest' },
      }).then(function (response) {
        // Without this check, an expired session made the server redirect to Login instead of
        // responding with the stream - response.ok would be true (a redirect is followed to a
        // 200 login page), so the code below would read the login page's HTML bytes as if they
        // were the SSE stream body: no recognizable event ever appears in it, so the UI just
        // hangs looking like fetching silently does nothing, with no error shown.
        if (window.handleUnauthenticatedAjax && window.handleUnauthenticatedAjax(response)) return;
        if (!response.ok) {
          return response.json().catch(function () { return {}; }).then(function (data) {
            handleSystemError({ message: data.message || 'Unable to start the fetching process.' });
            startBtn.disabled = false;
            throw new Error('start-fetch-rejected');
          });
        }

        var reader = response.body.getReader();
        var decoder = new TextDecoder();
        var buffer = '';
        var buttonReenabled = false;

        function pump() {
          return reader.read().then(function (result) {
            if (result.done) {
              processBuffer(buffer, true);
              startBtn.disabled = false;
              // The server only reconciles the local Fetch History row (CompleteFetchRunAsync/
              // FailFetchRunAsync) after ITS OWN read loop sees this same stream close - which is
              // exactly what "result.done" here means. Refreshing at that point (rather than the
              // instant run_complete/system_error is parsed) avoids a race where this table
              // refresh lands before the server has actually saved the final status, which would
              // otherwise show a stale "Ongoing" until the next unrelated refresh.
              refreshFetchHistory();
              return;
            }

            buffer += decoder.decode(result.value, { stream: true });
            buffer = processBuffer(buffer, false);

            if (stopStream && !buttonReenabled) {
              // run_complete arrived, or the run was stopped early (a failed connectivity_check
              // or a system_error) - re-enable the button right away for responsiveness, but keep
              // reading (rather than reader.cancel()) so the Fetch History refresh above still
              // waits for the connection's real end, per the ordering note there.
              startBtn.disabled = false;
              buttonReenabled = true;
            }

            return pump();
          });
        }

        return pump();
      }).catch(function () {
        startBtn.disabled = false;
        // The stream ended via a rejected read (dropped/reset connection, idle timeout, etc.)
        // rather than a clean result.done - refreshFetchHistory() above is the only place that
        // replaces the optimistic live row with the real, DB-backed row, so without this call here
        // too, an error-terminated stream left that live row stuck on screen (showing whatever it
        // last displayed) indefinitely, even though the server's own run reconciliation still
        // completes independently of this client connection.
        refreshFetchHistory();
      });
    }

    var pendingConfirmHandler = null;
    var confirmBtn = document.getElementById('confirmDialogConfirmBtn');
    var confirmCancelBtn = document.getElementById('confirmDialogCancelBtn');

    function clearPendingConfirm() {
      if (pendingConfirmHandler) {
        confirmBtn.removeEventListener('click', pendingConfirmHandler);
        pendingConfirmHandler = null;
      }
    }

    // A cancel/backdrop-dismiss/Esc never fires the Confirm click, so the listener added below
    // would otherwise accumulate across repeated open-then-cancel attempts and fire beginFetch()
    // multiple times on a later confirm. Clearing it whenever the shared dialog closes covers
    // every dismissal path, not just an explicit Cancel click.
    if (confirmModalEl) {
      confirmModalEl.addEventListener('hidden.bs.modal', clearPendingConfirm);
    }

    startBtn.addEventListener('click', function () {
      if (startBtn.disabled) return;

      if (confirmModal && confirmBtn) {
        document.getElementById('confirmDialogMessage').textContent = 'Are you sure you want to start the fetching process?';
        confirmBtn.className = 'btn btn-navy';
        confirmBtn.textContent = 'Yes';
        if (confirmCancelBtn) confirmCancelBtn.textContent = 'No';
        clearPendingConfirm();
        pendingConfirmHandler = function () {
          confirmModal.hide();
          beginFetch();
        };
        confirmBtn.addEventListener('click', pendingConfirmHandler);
        confirmModal.show();
      } else {
        beginFetch();
      }
    });
  }
})();
