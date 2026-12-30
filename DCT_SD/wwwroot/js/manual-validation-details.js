// Wires the Manual Validation Details page: document viewer navigation, the RD Code -> RD
// Name live lookup, the consolidated (logical) Title Record table with its Retrieve/Repeating
// Title Number Title Sequence flow, and the unified Save / Close (with remarks) / Ready for
// Migration flows with unsaved-changes tracking.
//
// STEP 11E (2026-12-23, Actual Manual Validation UI Integration) - cuts the Title Record section
// over from the old one-row-per-physical-record TitleRecords model to the consolidated
// LogicalTitleRecords model (Step 11D's SaveUnified/RetrieveLogicalTitleSequence/
// SelectLogicalTitleSequence endpoints), reusing those already-verified server implementations
// rather than introducing any client-side grouping/consolidation/Save logic of its own. The old
// physical Save/RetrieveTitleSequence/SelectTitleSequence endpoints are left completely
// unmodified server-side (Step 11D Section 15/Step 11E Section 15) - this page simply no longer
// calls them.
(function () {
  'use strict';

  document.addEventListener('DOMContentLoaded', function () {
    var form = document.getElementById('mvDetailsForm');
    if (!form) return;

    var recordId = document.getElementById('mvRecordId').value;
    var tokenInput = form.querySelector('input[name="__RequestVerificationToken"]');
    var token = tokenInput ? tokenInput.value : '';
    var anchorRecordIdEl = document.getElementById('mvAnchorRecordId');
    var editingSnapshotTokenEl = document.getElementById('mvEditingSnapshotToken');

    var registryOffices = JSON.parse((document.getElementById('mvRegistryOfficesData') || {}).textContent || '[]');
    var documents = JSON.parse((document.getElementById('mvDocumentsData') || {}).textContent || '[]');
    var documentTypes = JSON.parse((document.getElementById('mvDocumentTypesData') || {}).textContent || '[]');

    var logicalBodyEl = document.getElementById('mvLogicalTitleRecordsBody');
    var logicalFieldSuffixes = ['Title', 'TitleType', 'Plan', 'Block', 'Lot', 'TitleSeq'];

    // One generation counter per logical row, bumped whenever that row's own Title/TitleType
    // changes (an identity change) or a new Retrieve/Select is kicked off for it - and one counter
    // bumped for every row at once when RD Code changes (Section 6: "When RD Code changes,
    // invalidate all affected displayed Title Sequences and retrieval tokens"). A response is only
    // ever applied if its own captured generation still matches the row's CURRENT generation when
    // the response arrives - this is what stops a slow response for an identity the user has since
    // changed away from from populating the wrong row (Section 6's own worked example).
    var rowGeneration = {};

    // True for a row whose Title Sequence was explicitly (re)confirmed via Retrieve/Select since
    // the last Save/load, even if the confirmed value happens to textually equal what was already
    // displayed (Section 7's own worked example - record 102's still-blank TitleSequence still
    // needs this explicit confirmation to be recognized as a pending change, even though the
    // consolidated display already showed the same value from record 101).
    var pendingSequenceRetrieval = {};

    function logicalRowCount() {
      return logicalBodyEl ? logicalBodyEl.querySelectorAll('[data-logical-title-record-row]').length : 0;
    }

    function logicalFieldIds() {
      var ids = [];
      var count = logicalRowCount();
      for (var i = 0; i < count; i++) {
        logicalFieldSuffixes.forEach(function (suffix) { ids.push('mv' + suffix + '_' + i); });
      }
      return ids;
    }

    var fieldIds = ['mvRdCode', 'mvEntry', 'mvRdName', 'mvDocumentChangesJson', 'mvDocumentRenamesJson'].concat(logicalFieldIds());
    var fieldEls = {};
    fieldIds.forEach(function (id) {
      fieldEls[id] = document.getElementById(id);
    });

    function currentValues() {
      var v = {};
      fieldIds.forEach(function (id) {
        var el = fieldEls[id] || document.getElementById(id);
        v[id] = (el && el.value) || '';
      });
      return v;
    }

    var snapshot = currentValues();

    // Assigned inside the "Document viewer" block below (only when there are documents to show);
    // declared here as plain vars - not `function` declarations - so they stay reachable from
    // doSave() and the discard-without-saving handler further down, which sit outside that block.
    var applySavedDocuments = null;
    var revertPendingDocumentChange = null;

    function isDirty() {
      // Section 7 - an explicit Retrieve/Select confirmation always counts as a pending change,
      // independent of whether the displayed text value itself changed (see
      // pendingSequenceRetrieval's own comment above).
      if (Object.keys(pendingSequenceRetrieval).some(function (k) { return pendingSequenceRetrieval[k]; })) {
        return true;
      }
      var current = currentValues();
      return fieldIds.some(function (id) {
        return current[id] !== snapshot[id];
      });
    }

    function toast(message, variant) {
      if (window.showToast) window.showToast(message, variant);
    }

    // --- RD Code -> RD Name live lookup, plus whole-group Title Sequence invalidation ---
    if (fieldEls.mvRdCode) {
      fieldEls.mvRdCode.addEventListener('input', function () {
        var match = registryOffices.find(function (o) {
          return o.code === fieldEls.mvRdCode.value.trim();
        });
        fieldEls.mvRdName.value = match ? match.name : '';

        // Section 6 - RD Code is part of a Title Sequence's own bound identity server-side (see
        // ManualValidationService.ApplyLogicalTitleRecordChanges' rdCodeChanged handling), so a
        // change here invalidates every row's displayed sequence/token, not just one.
        var count = logicalRowCount();
        for (var i = 0; i < count; i++) {
          invalidateRowSequence(i);
        }
      });
    }

    // Clears one row's displayed Title Sequence + retrieval token + any pending-retrieval flag,
    // and bumps its generation so an in-flight Retrieve/Select response for the old identity is
    // ignored if it arrives after this (Section 6).
    function invalidateRowSequence(i) {
      var seqEl = document.getElementById('mvTitleSeq_' + i);
      var tokenEl = document.getElementById('mvTitleSeqToken_' + i);
      if (seqEl) seqEl.value = '';
      if (tokenEl) tokenEl.value = '';
      delete pendingSequenceRetrieval[i];
      rowGeneration[i] = (rowGeneration[i] || 0) + 1;
    }

    // Editing Title/TitleType invalidates any previously retrieved sequence for its own row only
    // (an identity change - Section 6). Plan/Block/Lot changes deliberately do NOT invalidate it
    // any more (Section 6: "Plan, Block, Lot and EntryNumberRange changes alone must not
    // invalidate Title Sequence") - this is a deliberate behavior change from the old physical-row
    // page, which used to clear it on any of the five fields. Delegated on the table body (not
    // bound per-row at load time) so a row rebuilt after Save (renderLogicalTitleRecords) is
    // covered automatically, with no re-binding step of its own.
    if (logicalBodyEl) {
      ['input', 'change'].forEach(function (eventName) {
        logicalBodyEl.addEventListener(eventName, function (e) {
          var el = e.target;
          if (!el.id) return;
          var match = /^mv(Title|TitleType)_(\d+)$/.exec(el.id);
          if (!match) return;
          invalidateRowSequence(Number(match[2]));
        });
      });
    }

    // --- Retrieve/Repeating Title Number Title Sequence (consolidated/logical) ---
    // Matching is staged server-side exactly as before: RD Code + Title Number + Title Type
    // first; if still ambiguous, the server returns every remaining candidate (a genuine
    // Repeating Title Number) for manual selection via the shared #ajaxModal. Never persists
    // (Step 11D Sections 6-7) - both the single-match and Repeating Title Number paths only ever
    // return a signed, time-limited retrieval token for the page's own eventual unified Save to
    // present as proof.
    var rtnModalEl = document.getElementById('ajaxModal');
    var rtnModalContentEl = document.getElementById('ajaxModalContent');
    var rtnModal = rtnModalEl && window.bootstrap ? bootstrap.Modal.getOrCreateInstance(rtnModalEl) : null;

    var showRepeatingTitleNumberModal = function (candidates, onSelect) {
      if (!rtnModalContentEl || !rtnModal) return;

      rtnModalContentEl.innerHTML =
        '<div class="modal-header">' +
        '<h5 class="modal-title">Repeating Title Number</h5>' +
        '<button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="Close"></button>' +
        '</div>' +
        '<div class="modal-body">' +
        '<div class="table-responsive"><table class="table table-hover align-middle">' +
        '<thead><tr><th>RD Code</th><th>Title Number</th><th>Title Type</th><th>Plan/Block/Lot</th><th>Title Sequence Number</th><th>Action</th></tr></thead>' +
        '<tbody id="mvRtnCandidatesBody"></tbody>' +
        '</table></div>' +
        '</div>' +
        '<div class="modal-footer"><button type="button" class="btn btn-outline-secondary" data-bs-dismiss="modal">Close</button></div>';

      var tbody = document.getElementById('mvRtnCandidatesBody');
      candidates.forEach(function (c) {
        var row = document.createElement('tr');
        [c.rdCode, c.title, c.titleType, c.pbl, c.sequence].forEach(function (value) {
          var td = document.createElement('td');
          td.textContent = value || '—';
          row.appendChild(td);
        });
        var actionTd = document.createElement('td');
        var selectBtn = document.createElement('button');
        selectBtn.type = 'button';
        selectBtn.className = 'btn btn-outline-secondary btn-sm';
        selectBtn.textContent = 'Select';
        selectBtn.addEventListener('click', function () {
          selectBtn.disabled = true;
          onSelect(c.sequence, function () { selectBtn.disabled = false; });
        });
        actionTd.appendChild(selectBtn);
        row.appendChild(actionTd);
        tbody.appendChild(row);
      });

      rtnModal.show();
    };

    // Delegated (not per-button) so a row rebuilt after Save (renderLogicalTitleRecords) is wired
    // automatically, with no re-binding step of its own.
    if (logicalBodyEl) {
      logicalBodyEl.addEventListener('click', function (e) {
        var retrieveBtn = e.target.closest('[data-mv-retrieve-title-seq]');
        if (!retrieveBtn) return;

        var i = Number(retrieveBtn.getAttribute('data-title-record-index'));
        var rowEl = retrieveBtn.closest('[data-logical-title-record-row]');
        if (!rowEl) return;

        var anchorRecordId = rowEl.getAttribute('data-anchor-record-id');
        var memberRecordIds = (rowEl.getAttribute('data-member-record-ids') || '').split(',').filter(Boolean);
        var titleEl = document.getElementById('mvTitle_' + i);
        var titleTypeEl = document.getElementById('mvTitleType_' + i);
        var seqEl = document.getElementById('mvTitleSeq_' + i);
        var seqTokenEl = document.getElementById('mvTitleSeqToken_' + i);

        // Applies a picked candidate from the Repeating Title Number modal - like the single-match
        // retrieve path below, this never persists to the database (SelectLogicalTitleSequence
        // only validates/confirms); `snapshot` is deliberately never updated here, and the
        // explicit confirmation is tracked via pendingSequenceRetrieval so isDirty() recognizes it
        // even if the displayed text doesn't change (Section 7).
        var applyConfirmed = function (generation, sequence, retrievalToken, onFailure, body) {
          fetch('/ManualValidation/SelectLogicalTitleSequence', { method: 'POST', body: body, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) {
              if (window.handleUnauthenticatedAjax && window.handleUnauthenticatedAjax(r)) return null;
              return r.json();
            })
            .then(function (data) {
              if (!data) return; // session expired - already redirected above
              if (rowGeneration[i] !== generation) return; // Section 6 - identity changed meanwhile, discard
              if (data.success) {
                seqEl.value = data.sequence;
                if (seqTokenEl) seqTokenEl.value = data.retrievalToken || '';
                pendingSequenceRetrieval[i] = true;
                if (rtnModal) rtnModal.hide();
                toast('Title Sequence retrieved successfully.', 'success');
              } else {
                toast(data.message || 'Could not confirm the Title Sequence. Please try again.', 'error');
                if (onFailure) onFailure();
              }
            })
            .catch(function () {
              toast('Could not confirm the Title Sequence. Please try again.', 'error');
              if (onFailure) onFailure();
            });
        };

        var rdCode = fieldEls.mvRdCode.value.trim();
        var title = titleEl.value.trim();
        var titleType = titleTypeEl.value.trim();

        if (!title || !titleType) {
          seqEl.value = '';
          toast('No Title Sequence record was found.');
          return;
        }

        var generation = (rowGeneration[i] = (rowGeneration[i] || 0) + 1);

        var params = {
          AnchorRecordId: anchorRecordId,
          RdCode: rdCode,
          Title: title,
          TitleType: titleType,
          EditingSnapshotToken: editingSnapshotTokenEl.value,
          __RequestVerificationToken: token,
        };
        memberRecordIds.forEach(function (id, idx) { params['MemberRecordIds[' + idx + ']'] = id; });

        fetch('/ManualValidation/RetrieveLogicalTitleSequence', { method: 'POST', body: new URLSearchParams(params), headers: { 'X-Requested-With': 'XMLHttpRequest' } })
          .then(function (r) {
            if (window.handleUnauthenticatedAjax && window.handleUnauthenticatedAjax(r)) return null;
            return r.json();
          })
          .then(function (data) {
            if (!data) return; // session expired - already redirected above
            if (rowGeneration[i] !== generation) return; // Section 6 - a newer request/edit has since superseded this one

            if (data.success) {
              seqEl.value = data.sequence;
              if (seqTokenEl) seqTokenEl.value = data.retrievalToken || '';
              pendingSequenceRetrieval[i] = true;
              toast('Title Sequence retrieved successfully.', 'success');
            } else if (data.ambiguous) {
              seqEl.value = '';
              showRepeatingTitleNumberModal(data.candidates || [], function (sequence, onFailure) {
                var selectParams = {
                  anchorRecordId: anchorRecordId,
                  editingSnapshotToken: editingSnapshotTokenEl.value,
                  pendingToken: data.retrievalToken || '',
                  selectedSequence: sequence,
                  __RequestVerificationToken: token,
                };
                memberRecordIds.forEach(function (id, idx) { selectParams['memberRecordIds[' + idx + ']'] = id; });
                applyConfirmed(generation, sequence, data.retrievalToken, onFailure, new URLSearchParams(selectParams));
              });
            } else {
              seqEl.value = '';
              toast(data.message || 'No Title Sequence record was found.');
            }
          })
          .catch(function () {
            toast('Could not retrieve the Title Sequence. Please try again.', 'error');
          });
      });
    }

    // --- Document viewer ---
    if (documents.length > 0) {
      var container = document.getElementById('mvViewer');
      var viewer = window.DctDocViewer.create(container);
      var headerRightEl = container.querySelector('[data-viewer-header-right]');
      var filenameEl = container.querySelector('[data-viewer-filename]');
      var listEl = document.getElementById('mvDocumentList');
      var docTypeText = document.getElementById('mvDocTypeText');
      var activeIndex = 0;

      // Zero or more pending "Others" -> real Document Type corrections, keyed by doc.id (one at
      // most per document - selecting again for the same document just replaces its own pending
      // choice). Never sent to the server except as part of Save itself; cleared entirely on a
      // successful save or on discard. { [docId]: { code, name } }
      var pendingChanges = {};

      // Which rows currently show their filename as an editable input, keyed by index (client
      // requirement, 2026-11-30: Edit just makes the name editable - no separate Save/Cancel per
      // row; the page's own existing Save button is what persists it). { [index]: true }
      var editingFilenameIndexes = {};
      // Zero or more pending Image File Name edits, keyed by doc.id - same deferred-until-Save
      // convention as pendingChanges above (never sent except as part of Save; cleared entirely
      // on a successful save or on discard). { [docId]: newFileName }
      var pendingFilenameChanges = {};
      var duplicateInFlight = {};

      function effectiveDocumentName(doc) {
        var p = pendingChanges[doc.id];
        return p ? p.name : doc.documentName;
      }

      function escapeRegExp(s) {
        return (s || '').replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
      }

      // Mirrors the server's SanitizeForFileName: a CodeLookups Document Name can contain
      // characters that aren't valid in a file name (e.g. a "/"), so the generated file name
      // replaces them with "_" - same substitution the OCR pipeline's own file names already use.
      function sanitizeForFileName(s) {
        return (s || '').replace(/[\/\\]/g, '_');
      }

      // Mirrors the server's NextDocumentSequenceNumber: the highest existing "_<N>" sequence
      // number already used by this record's documents that share this exact Document ID + Name
      // (matching "<DocumentID>_<DocumentName>_<N>.<ext>"), plus 1 - or 1 if none match. Looks at
      // ORIGINAL (persisted) documents first, then walks any OTHER pending changes targeting the
      // same type in a stable ascending-by-id order (matching the order Save submits and applies
      // them in) up to `excludeDocId`, so two documents pending the same type in the browser
      // preview as sequential numbers exactly like they will after Save - without needing to
      // recursively resolve each other's preview (which target the same type would deadlock).
      function nextDocumentSequenceNumber(excludeDocId, code, name) {
        var pattern = new RegExp('^' + escapeRegExp(sanitizeForFileName(code)) + '_' + escapeRegExp(sanitizeForFileName(name)) + '_(\\d+)\\.[^.]+$', 'i');
        var max = 0;
        documents.forEach(function (d) {
          if ((d.documentId || '').toLowerCase() !== code.toLowerCase()) return;
          if ((d.documentName || '').toLowerCase() !== name.toLowerCase()) return;
          var m = pattern.exec(d.renamedFileName || '');
          if (m) {
            var n = parseInt(m[1], 10);
            if (!isNaN(n) && n > max) max = n;
          }
        });

        var pendingIds = Object.keys(pendingChanges)
          .map(Number)
          .filter(function (id) {
            var p = pendingChanges[id];
            return p && p.code.toLowerCase() === code.toLowerCase() && p.name.toLowerCase() === name.toLowerCase();
          })
          .sort(function (a, b) { return a - b; });

        for (var i = 0; i < pendingIds.length; i++) {
          if (pendingIds[i] === excludeDocId) break;
          max++;
        }

        return max + 1;
      }

      // Mirrors the server's ApplyDocumentTypeChange naming rule
      // (<DocumentID>_<DocumentName>_<SequenceNumber><ext>) so the Image File Name a pending
      // correction will produce is visible immediately on selection, per the acceptance criteria
      // - this is only a preview: the actual rename happens on Save.
      function generatedFileName(doc, code, name) {
        var match = /\.[^.]+$/.exec(doc.renamedFileName || '');
        var ext = match ? match[0] : '';
        var seq = nextDocumentSequenceNumber(doc.id, code, name);
        return sanitizeForFileName(code) + '_' + sanitizeForFileName(name) + '_' + seq + ext;
      }

      function effectiveFileName(doc) {
        if (pendingFilenameChanges[doc.id] !== undefined) return pendingFilenameChanges[doc.id];
        var p = pendingChanges[doc.id];
        return p ? generatedFileName(doc, p.code, p.name) : doc.renamedFileName;
      }

      // Builds the searchable Document Type combobox around one already-populated, already-valued
      // <select> (see renderDocumentList) - a visible text input the user can either click to
      // browse every option (native dropdown behavior) or type into to filter by name, plus the
      // filtered list itself. The <select> stays hidden but present and fully functional: every
      // selection - by mouse or keyboard - sets select.value and dispatches a real 'change' event
      // on it, so the existing delegated change handler (pendingChanges, Save, DocumentsJson,
      // filename sequencing, etc.) drives off the exact same element/event it always has, entirely
      // unaware this UI exists. Returns the wrapper element to place next to the <select> in the DOM.
      function wireDocTypeCombobox(select) {
        var container = document.createElement('div');
        container.className = 'position-relative';
        container.style.minWidth = '200px';
        container.style.maxWidth = '260px';

        var input = document.createElement('input');
        input.type = 'text';
        input.className = 'form-control form-control-sm';
        input.setAttribute('autocomplete', 'off');
        input.placeholder = 'Select';

        var menu = document.createElement('div');
        menu.className = 'dropdown-menu p-0';
        menu.style.maxHeight = '220px';
        menu.style.overflowY = 'auto';
        menu.style.width = '100%';

        var activeIndex = -1;
        var currentMatches = [];

        function nameForCode(code) {
          if (!code) return '';
          var match = documentTypes.filter(function (t) { return t.code === code; })[0];
          return match ? match.name : '';
        }

        function closeMenu() {
          menu.classList.remove('show');
          menu.innerHTML = '';
          activeIndex = -1;
          currentMatches = [];
        }

        function highlight(index) {
          var items = menu.querySelectorAll('[data-doc-type-option]');
          Array.prototype.forEach.call(items, function (el, i) {
            el.classList.toggle('active', i === index);
          });
          if (items[index]) items[index].scrollIntoView({ block: 'nearest' });
        }

        function choose(type) {
          select.value = type.code;
          input.value = type.name;
          closeMenu();
          select.dispatchEvent(new Event('change', { bubbles: true }));
        }

        function openMenu(filterText) {
          var term = (filterText || '').trim().toLowerCase();
          currentMatches = documentTypes.filter(function (t) {
            return !term || t.name.toLowerCase().indexOf(term) !== -1;
          });

          menu.innerHTML = '';
          if (currentMatches.length === 0) {
            var empty = document.createElement('span');
            empty.className = 'dropdown-item-text text-muted small px-2 py-1 d-block';
            empty.textContent = 'No matching Document Type';
            menu.appendChild(empty);
          } else {
            currentMatches.forEach(function (t) {
              var item = document.createElement('button');
              item.type = 'button';
              item.className = 'dropdown-item small';
              item.textContent = t.name;
              item.setAttribute('data-doc-type-option', '');
              // mousedown (not click), with preventDefault, fires and completes before the
              // input's own blur handler - so choosing an option never races with (or gets
              // pre-empted by) the blur-triggered close/snap-back below.
              item.addEventListener('mousedown', function (e) {
                e.preventDefault();
                choose(t);
              });
              menu.appendChild(item);
            });
          }

          activeIndex = -1;
          menu.classList.add('show');
        }

        input.addEventListener('focus', function () {
          openMenu('');
          input.select();
        });

        input.addEventListener('input', function () {
          openMenu(input.value);
        });

        input.addEventListener('keydown', function (e) {
          if (e.key === 'ArrowDown') {
            e.preventDefault();
            if (!menu.classList.contains('show')) { openMenu(input.value); return; }
            if (currentMatches.length === 0) return;
            activeIndex = (activeIndex + 1) % currentMatches.length;
            highlight(activeIndex);
          } else if (e.key === 'ArrowUp') {
            e.preventDefault();
            if (currentMatches.length === 0) return;
            activeIndex = (activeIndex - 1 + currentMatches.length) % currentMatches.length;
            highlight(activeIndex);
          } else if (e.key === 'Enter') {
            e.preventDefault();
            if (activeIndex >= 0 && currentMatches[activeIndex]) {
              choose(currentMatches[activeIndex]);
            }
          } else if (e.key === 'Escape') {
            closeMenu();
            input.blur();
          }
        });

        // Leaving the field without picking an option (typed free text, or just clicked away)
        // never counts as a selection - snap the visible text back to whatever is actually
        // selected, exactly like a native <select> never changes value until something is
        // explicitly chosen.
        input.addEventListener('blur', function () {
          closeMenu();
          input.value = nameForCode(select.value);
        });

        input.value = nameForCode(select.value);
        container.appendChild(input);
        container.appendChild(menu);
        return container;
      }

      // Rebuilds the Supporting Documents table (never raw HTML from doc data - built via
      // textContent/DOM APIs) so a pending correction's preview name, and any Save-time reshuffle
      // from renaming (the list is sorted by Image File Name), are both reflected without a page
      // reload. The Document Type cell is the CodeLookups-backed dropdown itself, inline, when the
      // SERVER says this document can still have its Document Type changed
      // (canChangeDocumentType - true for a document that's still "Others" needing its first
      // correction, or one that was ever corrected from "Others" in the past, so a wrong pick can
      // still be fixed later, even after Save) - plain read-only text otherwise. The dropdown
      // defaults to this document's actual current type (doc.documentId) so its real value stays
      // visible at a glance, unless a pending change is already selected for it, or it's still
      // "OTHERS" and has never had a real type - both cases fall back to the "Select" placeholder.
      function renderDocumentList() {
        if (!listEl) return;
        listEl.innerHTML = '';
        documents.forEach(function (doc, index) {
          var row = document.createElement('tr');
          row.setAttribute('role', 'button');
          row.setAttribute('data-doc-index', String(index));
          row.style.cursor = 'pointer';
          row.classList.toggle('table-active', index === activeIndex);

          var idxTd = document.createElement('td');
          idxTd.className = 'small text-center';
          idxTd.style.whiteSpace = 'nowrap';
          idxTd.textContent = String(index + 1);

          var fileTd = document.createElement('td');
          // text-break (not a title tooltip) - matches this same table's own server-rendered
          // initial markup exactly (Details.cshtml's @for loop), so a long Image File Name or
          // Document Type wraps onto multiple lines instead of overflowing, with no data loss.
          fileTd.className = 'small font-monospace text-break';

          if (editingFilenameIndexes[index]) {
            // No Save/Cancel here (client requirement, 2026-11-30) - this is just a plain editable
            // input; the page's own existing Save button is what actually persists it (see the
            // 'input' listener below, which keeps pendingFilenameChanges/mvDocumentRenamesJson in
            // sync as the user types, exactly like the Document Type dropdown's own pendingChanges).
            var filenameInput = document.createElement('input');
            filenameInput.type = 'text';
            filenameInput.className = 'form-control form-control-sm';
            filenameInput.value = effectiveFileName(doc);
            filenameInput.setAttribute('data-doc-filename-input', '');
            filenameInput.setAttribute('data-doc-index', String(index));
            fileTd.appendChild(filenameInput);
          } else {
            var fileWrap = document.createElement('div');
            fileWrap.className = 'd-flex align-items-center gap-1 flex-wrap';

            var fileText = document.createElement('span');
            fileText.setAttribute('data-doc-filename-text', '');
            fileText.textContent = effectiveFileName(doc);

            var editFilenameBtn = document.createElement('button');
            editFilenameBtn.type = 'button';
            editFilenameBtn.className = 'btn btn-link btn-sm p-0';
            editFilenameBtn.textContent = 'Edit';
            editFilenameBtn.setAttribute('data-doc-edit-filename', '');
            editFilenameBtn.setAttribute('data-doc-index', String(index));

            fileWrap.appendChild(fileText);
            fileWrap.appendChild(editFilenameBtn);
            fileTd.appendChild(fileWrap);
          }

          var nameTd = document.createElement('td');
          nameTd.className = 'small fw-medium text-break';
          if (doc.canChangeDocumentType) {
            var wrapper = document.createElement('div');
            wrapper.className = 'd-flex align-items-center gap-1 flex-wrap';

            // The real, hidden <select> stays the single source of truth for the value and the
            // 'change' event - the searchable text input built around it (see
            // wireDocTypeCombobox) only ever drives IT, then dispatches a native 'change' on it,
            // so the existing delegated change handler below (pendingChanges, syncPendingChangesField,
            // Save, etc.) needs no changes at all: it still just reads select.value/selectedIndex
            // exactly as before.
            var select = document.createElement('select');
            select.className = 'form-select form-select-sm d-none';
            select.setAttribute('data-doc-type-select', '');
            select.setAttribute('data-doc-index', String(index));

            var placeholderOpt = document.createElement('option');
            placeholderOpt.value = '';
            placeholderOpt.textContent = 'Select';
            select.appendChild(placeholderOpt);

            documentTypes.forEach(function (t) {
              var opt = document.createElement('option');
              opt.value = t.code;
              opt.textContent = t.name;
              opt.setAttribute('data-name', t.name);
              select.appendChild(opt);
            });

            var pending = pendingChanges[doc.id];
            var currentCode = doc.documentId && doc.documentId.toUpperCase() !== 'OTHERS' ? doc.documentId : '';
            select.value = pending ? pending.code : currentCode;
            wrapper.appendChild(wireDocTypeCombobox(select));
            wrapper.appendChild(select);

            // No visible "Was Others" indicator, per request - CanChangeDocumentType (and the
            // underlying documentTypeCode marker it's based on) still fully drives whether this
            // row gets the dropdown at all, and still persists exactly as before; it's just no
            // longer surfaced as a badge in the UI.
            nameTd.appendChild(wrapper);
          } else {
            nameTd.textContent = effectiveDocumentName(doc);
          }

          var dupTd = document.createElement('td');
          dupTd.className = 'text-center';
          var dupCheckbox = document.createElement('input');
          dupCheckbox.type = 'checkbox';
          dupCheckbox.className = 'form-check-input';
          dupCheckbox.checked = !!doc.isDuplicate;
          dupCheckbox.disabled = !!duplicateInFlight[doc.id];
          dupCheckbox.setAttribute('data-doc-duplicate-checkbox', '');
          dupCheckbox.setAttribute('data-doc-index', String(index));
          dupCheckbox.setAttribute('aria-label', 'Mark as duplicate');
          dupTd.appendChild(dupCheckbox);

          row.appendChild(idxTd);
          row.appendChild(fileTd);
          row.appendChild(nameTd);
          row.appendChild(dupTd);
          listEl.appendChild(row);
        });
      }

      // The Image Viewer's own Document Type label just mirrors whichever document is currently
      // shown - always read-only there now that the editable control lives inline in the
      // Supporting Documents table (see renderDocumentList).
      function updateDocTypeControls() {
        var doc = documents[activeIndex];
        if (docTypeText) {
          docTypeText.textContent = effectiveDocumentName(doc);
        }
      }

      // Serializes every currently pending change into the one hidden field Save submits, in
      // ascending doc.id order - matching the order the server applies them in, so a document
      // that lands after another one targeting the same type gets the next sequence number.
      function syncPendingChangesField() {
        var ids = Object.keys(pendingChanges).map(Number).sort(function (a, b) { return a - b; });
        var arr = ids.map(function (id) {
          var p = pendingChanges[id];
          return { index: id, code: p.code, name: p.name };
        });
        document.getElementById('mvDocumentChangesJson').value = arr.length ? JSON.stringify(arr) : '';
      }

      function syncPendingFilenameChangesField() {
        var ids = Object.keys(pendingFilenameChanges).map(Number).sort(function (a, b) { return a - b; });
        var arr = ids.map(function (id) {
          return { index: id, fileName: pendingFilenameChanges[id] };
        });
        document.getElementById('mvDocumentRenamesJson').value = arr.length ? JSON.stringify(arr) : '';
      }

      function renderDoc() {
        var doc = documents[activeIndex];
        // doc.id is the 1-based position synthesized server-side (ManualValidationDocumentDto.Id);
        // the actual image file is always looked up server-side from that document's imagePath
        // in DocumentsJson - never a client-constructed path. The image itself only actually
        // changes once Save succeeds, so this always loads the ORIGINAL file - but the filename
        // label shown alongside it previews the pending correction's generated Image File Name,
        // per the acceptance criteria ("system shall automatically generate the corresponding
        // Image File Name" on selection).
        viewer.load('/ManualValidation/DocumentImage?id=' + recordId + '&documentId=' + doc.id, effectiveFileName(doc), { fitOnLoad: false });
        viewer.setNavDisabled(activeIndex === 0, activeIndex === documents.length - 1);
        if (headerRightEl) headerRightEl.textContent = 'Image ' + (activeIndex + 1) + ' of ' + documents.length;
        updateDocTypeControls();
        if (listEl) {
          Array.prototype.forEach.call(listEl.querySelectorAll('[data-doc-index]'), function (el) {
            var isActive = Number(el.getAttribute('data-doc-index')) === activeIndex;
            el.classList.toggle('table-active', isActive);
          });
        }
      }

      function selectDoc(index) {
        if (index < 0 || index >= documents.length) return;
        activeIndex = index;
        renderDoc();
      }

      // Drops every pending Document Type correction and restores the original documents/UI
      // state - used on discard (Close Without Saving) and is also safe to call after a failed
      // Save.
      revertPendingDocumentChange = function () {
        pendingChanges = {};
        syncPendingChangesField();
        pendingFilenameChanges = {};
        editingFilenameIndexes = {};
        syncPendingFilenameChangesField();
        renderDocumentList();
        updateDocTypeControls();
      };

      // Replaces the local documents array with the server's freshly re-sorted list after a
      // successful save (a rename changes Document Name, which the list/viewer are sorted by),
      // clears the pending-change state, and keeps showing the same document the user was on.
      applySavedDocuments = function (newDocuments) {
        if (!newDocuments || !newDocuments.length) return;
        var current = documents[activeIndex];
        documents = newDocuments;
        pendingChanges = {};
        syncPendingChangesField();
        pendingFilenameChanges = {};
        editingFilenameIndexes = {};
        syncPendingFilenameChangesField();

        var matchIndex = documents.findIndex(function (d) {
          return current && (d.renamedFileName === current.renamedFileName || d.id === current.id);
        });
        activeIndex = matchIndex >= 0 ? matchIndex : Math.min(activeIndex, documents.length - 1);

        renderDocumentList();
        renderDoc();
      }

      // Swaps in the server's freshly recomputed Documents list after a Duplicate-flag toggle or
      // filename rename (both immediate auto-saves, never deferred to the page's own Save button -
      // client requirement, 2026-11-30) and keeps showing the same document. Deliberately distinct
      // from applySavedDocuments above: that one also resets pendingChanges/DocumentChangesJson,
      // which would silently discard an in-progress (not-yet-Saved) Document Type selection the
      // user hasn't submitted yet - this one only swaps the list and re-renders.
      function applyRefreshedDocuments(newDocuments) {
        if (!newDocuments || !newDocuments.length) return;
        var current = documents[activeIndex];
        documents = newDocuments;

        var matchIndex = documents.findIndex(function (d) {
          return current && (d.renamedFileName === current.renamedFileName || d.id === current.id);
        });
        activeIndex = matchIndex >= 0 ? matchIndex : Math.min(activeIndex, documents.length - 1);

        renderDocumentList();
        renderDoc();
      }

      if (listEl) {
        listEl.addEventListener('click', function (e) {
          // Clicking the Duplicate checkbox or the filename input never re-selects the row/reloads
          // the viewer - the checkbox's own 'change' handler below drives the toggle, and typing
          // in the filename input shouldn't trigger a viewer reload mid-edit.
          if (e.target.closest('[data-doc-duplicate-checkbox]') || e.target.closest('[data-doc-filename-input]')) {
            return;
          }

          var editBtn = e.target.closest('[data-doc-edit-filename]');
          if (editBtn) {
            editingFilenameIndexes[Number(editBtn.getAttribute('data-doc-index'))] = true;
            renderDocumentList();
            return;
          }

          var item = e.target.closest('[data-doc-index]');
          if (!item) return;
          selectDoc(Number(item.getAttribute('data-doc-index')));
        });

        // Keeps pendingFilenameChanges/mvDocumentRenamesJson in sync as the user types - never
        // re-renders the list here (that would wipe the input's focus/cursor position on every
        // keystroke); the input element itself already shows what's typed. Submitted only as part
        // of the page's own Save button, same deferred-until-Save convention as the Document Type
        // dropdown's pendingChanges.
        listEl.addEventListener('input', function (e) {
          var filenameInput = e.target.closest('[data-doc-filename-input]');
          if (!filenameInput) return;

          var index = Number(filenameInput.getAttribute('data-doc-index'));
          var doc = documents[index];
          pendingFilenameChanges[doc.id] = filenameInput.value;
          syncPendingFilenameChangesField();
        });

        // Inline Document Type dropdown, one per eligible row (see renderDocumentList) - handled
        // via delegation since the row/select elements are rebuilt on every render. The click
        // handler above still also fires for a click landing on the select (selecting that row's
        // document into the Image Viewer), which is harmless and lets the user see the image
        // they're reclassifying without an extra click.
        listEl.addEventListener('change', function (e) {
          var dupCheckbox = e.target.closest('[data-doc-duplicate-checkbox]');
          if (dupCheckbox) {
            var dupIndex = Number(dupCheckbox.getAttribute('data-doc-index'));
            var dupDoc = documents[dupIndex];
            var newValue = dupCheckbox.checked;

            dupCheckbox.disabled = true;
            duplicateInFlight[dupDoc.id] = true;

            var dupBody = new URLSearchParams({ documentId: dupDoc.id, isDuplicate: newValue, __RequestVerificationToken: token });
            fetch('/ManualValidation/ToggleDocumentDuplicate/' + recordId, { method: 'POST', body: dupBody, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
              .then(function (r) {
                if (window.handleUnauthenticatedAjax && window.handleUnauthenticatedAjax(r)) return null;
                return r.json();
              })
              .then(function (data) {
                delete duplicateInFlight[dupDoc.id];
                if (!data) return;
                if (!data.success) {
                  toast(data.message || 'Unable to update the Duplicate flag. Please try again.', 'error');
                  dupCheckbox.checked = !newValue;
                  dupCheckbox.disabled = false;
                  return;
                }
                applyRefreshedDocuments(data.documents);
              })
              .catch(function () {
                delete duplicateInFlight[dupDoc.id];
                toast('Unable to update the Duplicate flag. Please try again.', 'error');
                dupCheckbox.checked = !newValue;
                dupCheckbox.disabled = false;
              });
            return;
          }

          var select = e.target.closest('[data-doc-type-select]');
          if (!select) return;

          var index = Number(select.getAttribute('data-doc-index'));
          var doc = documents[index];
          var code = select.value;
          if (!code) {
            delete pendingChanges[doc.id];
          } else {
            var opt = select.options[select.selectedIndex];
            pendingChanges[doc.id] = { code: code, name: opt.getAttribute('data-name') || opt.textContent };
          }
          syncPendingChangesField();
          renderDocumentList();
          if (index === activeIndex) {
            updateDocTypeControls();
            // Update just the filename label - not a full viewer.load(), which would reset
            // zoom/rotation/pan for no reason since the image itself hasn't changed.
            if (filenameEl) filenameEl.textContent = effectiveFileName(documents[activeIndex]);
          }
        });
      }

      container.addEventListener('docviewer:prev', function () { selectDoc(activeIndex - 1); });
      container.addEventListener('docviewer:next', function () { selectDoc(activeIndex + 1); });

      renderDocumentList();
      renderDoc();
    }

    // --- Remarks history pagination ---
    var remarksContainer = document.getElementById('mvRemarksHistory');

    function loadRemarks(pageNumber) {
      remarksContainer.setAttribute('aria-busy', 'true');
      fetch('/ManualValidation/RemarksHistoryInline?id=' + recordId + '&pageNumber=' + pageNumber, { headers: { 'X-Requested-With': 'XMLHttpRequest' } })
        .then(function (r) {
          if (window.handleUnauthenticatedAjax && window.handleUnauthenticatedAjax(r)) return null;
          if (!r.ok) {
            if (window.showToast) window.showToast('Could not load remarks history. Please try again.', 'error');
            return null;
          }
          return r.text();
        })
        .then(function (html) { if (html !== null) remarksContainer.innerHTML = html; })
        .catch(function () {
          if (window.showToast) window.showToast('Could not load remarks history. Please check your connection and try again.', 'error');
        })
        .finally(function () { remarksContainer.removeAttribute('aria-busy'); });
    }

    if (remarksContainer) {
      remarksContainer.addEventListener('click', function (e) {
        var btn = e.target.closest('[data-remarks-page]');
        if (!btn) return;
        loadRemarks(btn.getAttribute('data-remarks-page'));
      });
    }

    // Rebuilds the consolidated Title Record table body from the server's freshly recomputed
    // LogicalTitleRecords (Section 9 - "If previously separate Titles now have the same
    // compatible identity, render them as one logical Title Record" - row COUNT can legitimately
    // shrink/grow here, not just field values). Built via DOM APIs (never innerHTML with server
    // data), mirroring the Supporting Documents list's own renderDocumentList() pattern - the
    // Retrieve-button click handler and the Title/TitleType invalidation handler are both
    // delegated on logicalBodyEl itself (see their own setup above), so rebuilt rows need no
    // listener re-binding of their own.
    function renderLogicalTitleRecords(logicalRecords) {
      if (!logicalBodyEl || !logicalRecords) return;
      logicalBodyEl.innerHTML = '';
      rowGeneration = {};
      pendingSequenceRetrieval = {};

      logicalRecords.forEach(function (lr, i) {
        var memberMissing = {};
        (lr.members || []).forEach(function (m) {
          (m.missingFields || []).forEach(function (k) { memberMissing[k] = true; });
        });
        var hasIncompleteMember = (lr.members || []).some(function (m) { return (m.missingFields || []).length > 0; });
        var showIncompleteSequenceHint = hasIncompleteMember && !!lr.titleSequence;
        var memberRecordIds = lr.memberRecordIds || [];
        var anchorRecordId = memberRecordIds.length ? memberRecordIds[0] : 0;

        var row = document.createElement('tr');
        row.setAttribute('data-logical-title-record-row', '');
        row.setAttribute('data-title-record-index', String(i));
        row.setAttribute('data-member-record-ids', memberRecordIds.join(','));
        row.setAttribute('data-anchor-record-id', String(anchorRecordId));

        function cell(className) {
          var td = document.createElement('td');
          if (className) td.className = className;
          row.appendChild(td);
          return td;
        }

        function hidden(parent, name, value) {
          var input = document.createElement('input');
          input.type = 'hidden';
          input.name = name;
          input.value = value == null ? '' : value;
          parent.appendChild(input);
          return input;
        }

        function textInput(parent, id, name, value, ariaLabel) {
          var input = document.createElement('input');
          input.type = 'text';
          input.className = 'form-control form-control-sm';
          input.id = id;
          input.name = name;
          input.value = value || '';
          input.setAttribute('aria-label', ariaLabel);
          parent.appendChild(input);
          return input;
        }

        var idxTd = document.createElement('td');
        idxTd.className = 'small text-muted';
        idxTd.textContent = String(i + 1);
        row.appendChild(idxTd);

        var titleTd = cell(memberMissing.title ? 'mb-3 missing-field' : 'mb-3');
        hidden(titleTd, 'LogicalTitleRecords[' + i + '].AnchorRecordId', anchorRecordId);
        memberRecordIds.forEach(function (id, m) { hidden(titleTd, 'LogicalTitleRecords[' + i + '].MemberRecordIds[' + m + ']', id); });
        hidden(titleTd, 'LogicalTitleRecords[' + i + '].OriginalTitle', lr.title);
        hidden(titleTd, 'LogicalTitleRecords[' + i + '].OriginalTitleType', lr.titleType);
        hidden(titleTd, 'LogicalTitleRecords[' + i + '].OriginalPlan', lr.plan);
        hidden(titleTd, 'LogicalTitleRecords[' + i + '].OriginalBlock', lr.block);
        hidden(titleTd, 'LogicalTitleRecords[' + i + '].OriginalLot', lr.lot);
        hidden(titleTd, 'LogicalTitleRecords[' + i + '].OriginalTitleSequence', lr.titleSequence);
        hidden(titleTd, 'LogicalTitleRecords[' + i + '].TitleSequenceRetrievalToken', '').id = 'mvTitleSeqToken_' + i;
        textInput(titleTd, 'mvTitle_' + i, 'LogicalTitleRecords[' + i + '].Title', lr.title, 'Title Number');

        var typeTd = cell(memberMissing.titleType ? 'mb-3 missing-field' : 'mb-3');
        var select = document.createElement('select');
        select.className = 'form-select form-select-sm';
        select.id = 'mvTitleType_' + i;
        select.name = 'LogicalTitleRecords[' + i + '].TitleType';
        select.setAttribute('aria-label', 'Title Type');
        [['', 'Select'], ['TCT', 'TCT'], ['OCT', 'OCT'], ['CCT', 'CCT']].forEach(function (pair) {
          var opt = document.createElement('option');
          opt.value = pair[0];
          opt.textContent = pair[1];
          if (pair[0] && pair[0] === lr.titleType) opt.selected = true;
          select.appendChild(opt);
        });
        typeTd.appendChild(select);

        textInput(cell(memberMissing.plan ? 'mb-3 missing-field' : 'mb-3'), 'mvPlan_' + i, 'LogicalTitleRecords[' + i + '].Plan', lr.plan, 'Plan Number');
        textInput(cell(memberMissing.block ? 'mb-3 missing-field' : 'mb-3'), 'mvBlock_' + i, 'LogicalTitleRecords[' + i + '].Block', lr.block, 'Block Number');
        textInput(cell(memberMissing.lot ? 'mb-3 missing-field' : 'mb-3'), 'mvLot_' + i, 'LogicalTitleRecords[' + i + '].Lot', lr.lot, 'Lot Number');

        var seqTd = cell((memberMissing.titleSequence || showIncompleteSequenceHint) ? 'mb-3 missing-field' : 'mb-3');
        if (showIncompleteSequenceHint) {
          seqTd.title = 'Retrieved for one or more members only - some physical records in this Title Record still have missing fields.';
        }
        var seqInput = textInput(seqTd, 'mvTitleSeq_' + i, 'LogicalTitleRecords[' + i + '].TitleSequence', lr.titleSequence, 'Title Sequence');
        seqInput.readOnly = true;
        seqInput.classList.add('bg-body-secondary', 'font-monospace');
        if (!lr.titleSequence) seqInput.placeholder = 'Not yet retrieved';

        var actionTd = cell(null);
        var retrieveBtn = document.createElement('button');
        retrieveBtn.type = 'button';
        retrieveBtn.className = 'btn btn-outline-secondary btn-sm w-100';
        retrieveBtn.setAttribute('data-mv-retrieve-title-seq', '');
        retrieveBtn.setAttribute('data-title-record-index', String(i));
        retrieveBtn.textContent = 'Retrieve Title Sequence';
        actionTd.appendChild(retrieveBtn);

        logicalBodyEl.appendChild(row);
      });
    }

    // --- Save ---
    // Section 8 - "Prevent duplicate Save submissions while a request is in progress." Guarded
    // here (not just on the Save button's own click handler) so every caller of doSave - the plain
    // Save button, Save and Close, and Ready for Migration's own silent pre-save - shares the same
    // single in-flight request, and a second click/invocation while one is still pending is simply
    // ignored rather than firing a second overlapping SaveUnified call.
    var saveInFlight = false;
    var saveButtons = [document.getElementById('mvSaveBtn'), document.getElementById('mvSaveAndCloseBtn')];

    function setSaveButtonsDisabled(disabled) {
      saveButtons.forEach(function (btn) { if (btn) btn.disabled = disabled; });
    }

    function doSave(silent) {
      if (saveInFlight) {
        return Promise.resolve(false);
      }

      if (!isDirty()) {
        if (!silent) toast('No changes detected.');
        return Promise.resolve(true);
      }

      saveInFlight = true;
      setSaveButtonsDisabled(true);

      var formData = new FormData(form);
      return fetch('/ManualValidation/SaveUnified/' + recordId, { method: 'POST', body: formData, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
        .then(function (r) {
          if (window.handleUnauthenticatedAjax && window.handleUnauthenticatedAjax(r)) return null;
          // The server only ever returns JSON from this endpoint for the outcomes it expects
          // (success, or a recognized business/file-system/conflict/snapshot failure - see
          // ManualValidationController.SaveUnified); anything else (an unhandled exception, a
          // network-level failure) falls back to the app's generic HTML error page or an empty
          // body, which r.json() can't parse - without checking r.ok/content-type first, that
          // parse failure used to reject this promise with no .catch() anywhere in the chain, so
          // Save would silently do nothing at all in the browser.
          if (!r.ok) {
            throw new Error('Save request failed with status ' + r.status);
          }
          return r.json();
        })
        .then(function (data) {
          if (!data) return false; // session expired - already redirected above
          if (!data.success) {
            // Section 4 - a stale/tampered snapshot, stale membership, or any other rejected Save
            // leaves every unsaved input exactly as it was (no auto-retry with a fresh snapshot -
            // the user must explicitly refresh/reopen) - only the pending Document Type
            // correction is dropped, per the existing Save acceptance criteria.
            toast(data.message || 'Unable to save changes.', 'error');
            if (typeof revertPendingDocumentChange === 'function') revertPendingDocumentChange();
            return false;
          }
          fieldEls.mvRdName.value = data.rdName || '';
          if (typeof applySavedDocuments === 'function') applySavedDocuments(data.documents);
          renderLogicalTitleRecords(data.logicalTitleRecords || []);
          if (editingSnapshotTokenEl) editingSnapshotTokenEl.value = data.editingSnapshotToken || '';
          fieldIds = ['mvRdCode', 'mvEntry', 'mvRdName', 'mvDocumentChangesJson', 'mvDocumentRenamesJson'].concat(logicalFieldIds());
          fieldEls = {};
          fieldIds.forEach(function (id) { fieldEls[id] = document.getElementById(id); });
          snapshot = currentValues();
          applyMissingFields(data.missingFields || []);
          if (!silent) toast('Saved Successfully.', 'success');
          loadRemarks(1);
          return true;
        })
        .catch(function (err) {
          toast('Unable to save changes. Please try again.', 'error');
          if (typeof revertPendingDocumentChange === 'function') revertPendingDocumentChange();
          if (window.console) console.error('Manual Validation Save failed', err);
          return false;
        })
        .then(function (result) {
          saveInFlight = false;
          setSaveButtonsDisabled(false);
          return result;
        });
    }

    // General Information fields only (rdCode/rdName/entry) - shown once, shared by the whole
    // group, so they're outside the per-Title-Record loop above.
    function applyMissingFields(missing) {
      var map = { rdCode: 'mvRdCode', rdName: 'mvRdName', entry: 'mvEntry' };
      var missingSet = {};
      missing.forEach(function (k) { missingSet[k] = true; });
      Object.keys(map).forEach(function (key) {
        var el = fieldEls[map[key]];
        if (!el) return;
        var wrapper = el.closest('.mb-3');
        if (wrapper) wrapper.classList.toggle('missing-field', !!missingSet[key]);
      });
    }

    document.getElementById('mvSaveBtn').addEventListener('click', function () {
      doSave(false);
    });

    // --- Ready for Migration ---
    // Replaces the old direct-click Migrate action with an explicit confirmation, reusing the
    // one shared #confirmDialog modal (same one rd-config.js's Start Fetching uses) rather than
    // adding a page-specific modal. Confirm still silently saves any pending edits first (doSave)
    // before marking the record ready, matching the old Migrate flow's behavior; Cancel performs
    // no server call at all - the record's Status is left exactly as it was.
    //
    // One button, one click (changed 2026-12-01 from "clicked repeatedly, one combination per
    // click"): the server now queues every not-yet-attempted Entry-Number-Range x Title-Sequence
    // combination in this record's group at once, so a single click always redirects to the
    // Manual Validation list (combinations still aren't displayed individually on this page - see
    // them on Migration Monitoring instead). A plain page reload (no redirect) only happens on the
    // rare near-simultaneous duplicate-click race.
    var readyForMigrationBtn = document.getElementById('mvReadyForMigrationBtn');
    if (readyForMigrationBtn) {
      var rfmModalEl = document.getElementById('confirmDialog');
      var rfmModal = rfmModalEl && window.bootstrap ? bootstrap.Modal.getOrCreateInstance(rfmModalEl) : null;
      var rfmConfirmBtn = document.getElementById('confirmDialogConfirmBtn');
      var rfmCancelBtn = document.getElementById('confirmDialogCancelBtn');
      var rfmPendingHandler = null;

      function clearPendingRfmConfirm() {
        if (rfmPendingHandler) {
          rfmConfirmBtn.removeEventListener('click', rfmPendingHandler);
          rfmPendingHandler = null;
        }
      }

      if (rfmModalEl) {
        rfmModalEl.addEventListener('hidden.bs.modal', clearPendingRfmConfirm);
      }

      function setRfmProcessing(isProcessing) {
        readyForMigrationBtn.disabled = isProcessing;
        rfmConfirmBtn.disabled = isProcessing;
      }

      readyForMigrationBtn.addEventListener('click', function () {
        if (!rfmModal || !rfmConfirmBtn || readyForMigrationBtn.disabled) return;

        document.getElementById('confirmDialogMessage').textContent = 'Are you sure you want to mark this Entry Record as Ready for Migration?';
        rfmConfirmBtn.className = 'btn btn-navy';
        rfmConfirmBtn.textContent = 'Confirm';
        if (rfmCancelBtn) rfmCancelBtn.textContent = 'Cancel';
        clearPendingRfmConfirm();
        rfmPendingHandler = function () {
          if (rfmConfirmBtn.disabled) return; // already processing a previous click
          setRfmProcessing(true);
          rfmModal.hide();
          doSave(true).then(function (saved) {
            if (!saved) { setRfmProcessing(false); return; }
            // STEP 11F - always the snapshot doSave() just refreshed (or, if there was nothing to
            // save, the one already in the field from the last Details load/Save) - never a stale
            // pre-Save token. The server independently re-validates it as the confirmed group this
            // migration preparation is scoped to.
            var body = new URLSearchParams({
              editingSnapshotToken: editingSnapshotTokenEl ? editingSnapshotTokenEl.value : '',
              __RequestVerificationToken: token
            });
            fetch('/ManualValidation/ReadyForMigration/' + recordId, { method: 'POST', body: body, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
              .then(function (r) {
                if (window.handleUnauthenticatedAjax && window.handleUnauthenticatedAjax(r)) return null;
                return r.json();
              })
              .then(function (data) {
                if (!data) return; // session expired - already redirected above
                if (!data.success) {
                  toast(data.message || 'Unable to mark this record as Ready for Migration.', 'error');
                  setRfmProcessing(false);
                  return;
                }
                // No success toast at all here (client requirement, 2026-11-28: neither the
                // "queued" message nor the "all done" message are in the acceptance criteria) -
                // redirect straight to the Manual Validation list once nothing is left, same as the
                // old one-shot flow used to; otherwise just reload this page silently so the same
                // button is usable again for the next combination.
                if (data.redirect) {
                  window.location.href = '/ManualValidation';
                  return;
                }
                window.location.reload();
              })
              .catch(function () {
                toast('Unable to mark this record as Ready for Migration. Please try again.', 'error');
                setRfmProcessing(false);
              });
          });
        };
        rfmConfirmBtn.addEventListener('click', rfmPendingHandler);
        rfmModal.show();
      });
    }

    // --- Close (with remarks) / unsaved-changes flow ---
    var closeModalEl = document.getElementById('mvCloseModal');
    var unsavedModalEl = document.getElementById('mvUnsavedModal');
    var closeModal = window.bootstrap ? new bootstrap.Modal(closeModalEl) : null;
    var unsavedModal = window.bootstrap ? new bootstrap.Modal(unsavedModalEl) : null;
    var closeRemarksText = document.getElementById('mvCloseRemarksText');
    var closeRemarksError = document.getElementById('mvCloseRemarksError');

    // Close simply navigates back to the Manual Validation list - no remarks step. With no
    // unsaved changes it happens immediately; with unsaved changes, mvUnsavedModal ("You have
    // unsaved changes. Do you want to save your changes before closing?") gates it first, exactly
    // per the acceptance criteria. The older remarks-required Close (mvCloseModal/CloseAsync)
    // stays fully implemented below but is no longer wired to this button - see the note there.
    function closePage() {
      window.location.href = '/ManualValidation';
    }

    document.getElementById('mvCloseBtn').addEventListener('click', function () {
      if (isDirty()) {
        unsavedModal.show();
        return;
      }
      closePage();
    });

    // Kept intact but no longer reachable from the Close button (see closePage above) or from
    // Save and Close / Close Without Saving below - the acceptance criteria for the unsaved-
    // changes flow defines Close purely as "navigate back to the list," with no remarks step in
    // any of its outcomes. CloseAsync/mvCloseModal/this handler are left fully working exactly as
    // they were built, only unwired, so nothing here is deleted or altered.
    document.getElementById('mvCloseConfirmBtn').addEventListener('click', function () {
      var val = closeRemarksText.value.trim();
      if (!val) {
        closeRemarksError.classList.remove('d-none');
        return;
      }
      var body = new URLSearchParams({ remarks: val, __RequestVerificationToken: token });
      fetch('/ManualValidation/Close/' + recordId, { method: 'POST', body: body, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
        .then(function (r) {
          if (window.handleUnauthenticatedAjax && window.handleUnauthenticatedAjax(r)) return null;
          return r.json();
        })
        .then(function (data) {
          if (!data) return; // session expired - already redirected above
          if (!data.success) {
            toast(data.message || 'Unable to close this record.', 'error');
            return;
          }
          closeModal.hide();
          toast(data.message, 'success');
          setTimeout(function () { window.location.href = '/ManualValidation'; }, 700);
        })
        .catch(function () {
          toast('Unable to close this record. Please try again.', 'error');
        });
    });

    // Save and Close reuses doSave() exactly as the plain Save button does - same endpoint, same
    // DocumentsJson/imagePath/physical-rename/cross-Title-Number sync, same single Action History
    // "Saved" entry (doSave doesn't call anything twice, so there's no duplicate entry to guard
    // against). silent=true only suppresses the "Saved Successfully." toast, since the page is
    // navigating away immediately after; a failure still shows doSave's own error toast and
    // leaves every unsaved field/pending change exactly as it was (doSave only ever resets
    // `snapshot` or reverts pending changes on its own success/failure paths), so the user stays
    // on the page with their changes intact and can retry or Cancel - closePage() only runs when
    // doSave resolves true.
    document.getElementById('mvSaveAndCloseBtn').addEventListener('click', function () {
      unsavedModal.hide();
      doSave(true).then(function (saved) {
        if (saved) closePage();
      });
    });

    // Close Without Saving discards every pending change purely client-side (reset the tracked
    // fields back to the load-time snapshot, drop any pending Document Type correction) and never
    // calls the server at all - no Save request, so DocumentsJson/imagePath/the physical file/the
    // database are never touched and no Action History entry is written.
    document.getElementById('mvDiscardAndCloseBtn').addEventListener('click', function () {
      unsavedModal.hide();
      fieldIds.forEach(function (id) {
        fieldEls[id].value = snapshot[id];
      });
      if (typeof revertPendingDocumentChange === 'function') revertPendingDocumentChange();
      closePage();
    });

    // Lets the global inactivity timer (inactivity-timer.js) save this page's in-progress edits
    // right before it force-ends the session on the 15-minute mark - reuses the exact same Save
    // request the Save button triggers, just silent (no "Saved Successfully." toast, since the
    // session is about to end anyway). A no-op if nothing is actually dirty (doSave's own check).
    if (window.dctInactivity) {
      window.dctInactivity.registerSaveHook(function () {
        return doSave(true);
      });
    }
  });
})();
