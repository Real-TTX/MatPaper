// MatPaper - the few behaviours of the app that the MatUi toolkit (wwwroot/matui) does not bring: the service worker of the PWA, a busy mark on
// a form that is on its way, rows that open their page, the share sheet for files in the installed app, archive numbers, the fields of a document
// (suggestions, the reasons of the recognition, the presets of its recipient), the preview of the appearance page. Everything else (menu, theme, dialogs, pickers, validation, tabs) is the toolkit's; texts come from the server as data attributes.
(function () {
    "use strict";

    var doc = document;
    var root = doc.documentElement;

    function closest(el, selector) {
        return el && el.closest ? el.closest(selector) : null;
    }

    // ---- PWA: register the service worker for the offline shell and installability.
    function registerServiceWorker() {
        if (!("serviceWorker" in navigator)) { return; }
        navigator.serviceWorker.register("/service-worker.js").catch(function () { /* registration failure is non-fatal */ });
    }

    // ---- A page answered by a handler button (Test, Preview, ...) keeps "?handler=..." in its address, and the form without an action
    // would post "Save" to that same handler. Drop it from the address.
    function cleanHandlerFromAddress() {
        if (!root.hasAttribute("data-posted")) { return; }
        var url = new URL(location.href);
        if (url.searchParams.has("handler")) {
            url.searchParams.delete("handler");
            history.replaceState(null, "", url.pathname + url.search + url.hash);
        }
    }

    // ---- Busy state: a slow POST used to look like nothing happened, so people clicked again. The button is marked instead of disabled:
    // a disabled submitter is not sent, which would drop the name/value that tells the handler which action was chosen.
    function wireBusyForms() {
        // Bubble phase on purpose: a page script that cancels its own submit (the uploader posts by XHR) runs first, and a cancelled submit
        // is not a request in flight.
        doc.addEventListener("submit", function (event) {
            var form = event.target;
            if (!(form instanceof HTMLFormElement) || form.hasAttribute("data-no-busy") || event.defaultPrevented) { return; }
            if (form.getAttribute("data-busy") === "1") { event.preventDefault(); return; }
            // a form that only asks for a page of a list is no work worth a spinner
            if ((form.getAttribute("method") || "get").toLowerCase() === "get") { return; }

            form.setAttribute("data-busy", "1");
            var submitter = event.submitter || form.querySelector("[type=submit]");
            if (submitter) {
                submitter.setAttribute("aria-busy", "true");
                submitter.classList.add("is-loading");
            }

            // A validation failure or a cancelled navigation must not leave the form stuck, so let go again after a moment.
            window.setTimeout(function () {
                form.removeAttribute("data-busy");
                if (submitter) {
                    submitter.removeAttribute("aria-busy");
                    submitter.classList.remove("is-loading");
                }
            }, 15000);
        });
    }

    // ---- Clickable rows: a row with data-row-href opens its page; anything interactive inside the row wins, and so does a text selection.
    function wireRowLinks() {
        doc.addEventListener("click", function (event) {
            var row = closest(event.target, "[data-row-href]");
            if (!row) { return; }
            if (closest(event.target, "a, button, input, select, textarea, label, [data-confirm]")) { return; }
            var selection = window.getSelection();
            if (selection && selection.toString().length > 0) { return; }

            var href = row.getAttribute("data-row-href");
            if (event.metaKey || event.ctrlKey || event.button === 1) {
                window.open(href, "_blank", "noopener");
            } else {
                window.location.href = href;
            }
        });

        // Keyboard: a row is reachable with Tab and opens with Enter.
        doc.addEventListener("keydown", function (event) {
            if (event.key !== "Enter") { return; }
            var row = closest(event.target, "[data-row-href]");
            if (row && event.target === row) { window.location.href = row.getAttribute("data-row-href"); }
        });
    }

    // ---- The installed app does not zoom the page by pinching or double-tapping (iOS ignores the viewport hint in Safari).
    // Places that need zoom - the page viewer, the scanner - bring their own.
    function noGestureZoom() {
        if (!isStandalone()) { return; }
        ["gesturestart", "gesturechange", "gestureend"].forEach(function (name) {
            doc.addEventListener(name, function (event) { event.preventDefault(); }, { passive: false });
        });
    }

    // ---- Files in the installed app: it has no address bar and no back button. A link to a file - a download, the XML of an e-invoice -
    // would open the file in the app's own window and trap the user there until the app is restarted. Here such a link fetches the file and
    // hands it to the share sheet ("Save to Files", Mail ...) instead; the page stays where it is. In a normal browser tab nothing changes.
    function isStandalone() {
        return window.navigator.standalone === true
            || (typeof window.matchMedia === "function" && window.matchMedia("(display-mode: standalone)").matches);
    }

    function text(key, fallback) {
        var el = doc.getElementById("viewer-i18n");
        return (el && el.getAttribute("data-" + key)) || fallback;
    }

    function fileNameOf(response, fallback) {
        var disposition = response.headers.get("Content-Disposition") || "";
        var star = /filename\*=UTF-8''([^;]+)/i.exec(disposition);
        if (star) { try { return decodeURIComponent(star[1]); } catch (e) { /* fall through */ } }
        var plain = /filename="?([^";]+)"?/i.exec(disposition);
        return plain ? plain[1] : fallback;
    }

    var sheet = null;

    function buildSheet() {
        sheet = doc.createElement("dialog");
        sheet.className = "mat-dialog mat-dialog--sm";
        sheet.setAttribute("aria-label", text("download", "Download"));
        sheet.innerHTML =
            '<div class="mat-dialog__form">' +
            '<div class="mat-dialog__head"><h2 class="mat-dialog__title"></h2>' +
            '<button type="button" class="mat-btn mat-btn--ghost mat-btn--icon mat-dialog__close" data-dialog-close aria-label=""><svg class="mat-icon" aria-hidden="true" focusable="false"><use href="#mat-i-x"></use></svg></button></div>' +
            '<div class="mat-dialog__body"><p class="mp-sheet__text"></p></div>' +
            '<div class="mat-dialog__foot"><div class="mat-btn-row mat-btn-row--plain">' +
            '<button type="button" class="mat-btn mat-btn--primary" data-sheet="save" hidden></button>' +
            '<button type="button" class="mat-btn mat-btn--secondary" data-dialog-close></button></div></div></div>';
        sheet.querySelector(".mat-dialog__title").textContent = text("download", "Download");
        sheet.querySelector(".mat-dialog__close").setAttribute("aria-label", text("close", "Close"));
        sheet.querySelector(".mat-btn--secondary").textContent = text("close", "Close");
        doc.body.appendChild(sheet);
    }

    // Prepares the file, then waits for a tap on "Save / share": the share sheet only opens straight after a tap.
    function openSheet(url) {
        if (!sheet) { buildSheet(); }
        var message = sheet.querySelector(".mp-sheet__text");
        var save = sheet.querySelector('[data-sheet="save"]');
        message.textContent = text("dl-preparing", "Preparing the file …");
        save.hidden = true;
        if (!sheet.open) { window.MatUi.dialog.open(sheet); }

        fetch(url, { credentials: "same-origin" })
            .then(function (response) {
                if (!response.ok) { throw new Error("download"); }
                return response.blob().then(function (blob) {
                    return new File([blob], fileNameOf(response, "document"), { type: blob.type || "application/octet-stream" });
                });
            })
            .then(function (file) {
                var canShare = typeof navigator.canShare === "function" && typeof navigator.share === "function" && navigator.canShare({ files: [file] });
                if (!canShare) {
                    message.textContent = text("dl-unsupported", "This device cannot save files from the app. Open MatPaper in the browser to download.");
                    return;
                }
                message.textContent = file.name;
                save.textContent = text("dl-save", "Save or share");
                save.hidden = false;
                save.onclick = function () {
                    navigator.share({ files: [file], title: file.name })
                        .then(function () { window.MatUi.dialog.close(sheet); })
                        .catch(function (error) { if (!error || error.name !== "AbortError") { message.textContent = text("dl-failed", "The file could not be saved."); } });
                };
            })
            .catch(function () { message.textContent = text("dl-failed", "The file could not be saved."); });
    }

    window.MatPaperDownload = { open: openSheet, isStandalone: isStandalone };

    function wireDownloadLinks() {
        if (!isStandalone()) { return; }
        doc.addEventListener("click", function (event) {
            var link = closest(event.target, "a[href]");
            if (!link || link.hasAttribute("data-viewer-download") || link.hasAttribute("data-viewer-token")) { return; }
            var href = link.getAttribute("href") || "";
            if (!/\/download(\?|$)|\/xml(\?|$)|[?&]download=true/.test(href)) { return; }
            event.preventDefault();
            event.stopPropagation();
            openSheet(link.href);
        }, true);
    }

    // ---- A control with data-autosubmit sends its form as soon as it changes (a switch that applies at once, rule FORM-04 of the toolkit: a switch is not saved with a button).
    function wireAutoSubmit() {
        doc.addEventListener("change", function (event) {
            var el = event.target;
            if (!el.hasAttribute || !el.hasAttribute("data-autosubmit") || !el.form) { return; }
            if (typeof el.form.requestSubmit === "function") { el.form.requestSubmit(); } else { el.form.submit(); }
        });
    }

    // ---- Tabs of the toolkit (data-tabs): the tab is kept in the address (#panel) and across a postback of the page (Test connection ...), and a tab
    // with a problem opens first, so the message is not hidden behind another tab.
    function wireTabs() {
        doc.querySelectorAll("[data-tabs]").forEach(function (group) {
            var tabs = Array.prototype.slice.call(group.querySelectorAll('[role="tab"]'));
            if (tabs.length === 0) { return; }
            function panelOf(tab) { return doc.getElementById(tab.getAttribute("aria-controls")); }

            group.addEventListener("click", function (event) {
                var tab = closest(event.target, '[role="tab"]');
                if (tab && history.replaceState) { history.replaceState(null, "", "#" + tab.getAttribute("aria-controls")); }
            });

            var key = "mp-tab:" + location.pathname;
            var remembered = null;
            try {
                var saved = JSON.parse(sessionStorage.getItem(key) || "null");
                if (saved && Date.now() - saved.at < 15000) { remembered = saved.panel; }
                sessionStorage.removeItem(key);
            } catch (err) { /* storage unavailable */ }
            group.addEventListener("submit", function () {
                var selected = group.querySelector('[role="tab"][aria-selected="true"]');
                try { sessionStorage.setItem(key, JSON.stringify({ panel: selected && selected.getAttribute("aria-controls"), at: Date.now() })); } catch (err) { /* storage unavailable */ }
            }, true);

            var wanted = (location.hash || "").slice(1) || remembered;
            var withError = tabs.filter(function (tab) { var panel = panelOf(tab); return panel && panel.querySelector(".mat-field.is-invalid, .mat-error:not(:empty)"); })[0];
            var target = withError || tabs.filter(function (tab) { return tab.getAttribute("aria-controls") === wanted; })[0];
            if (target && target.getAttribute("aria-selected") !== "true") { target.click(); }
        });
    }

    // ---- A run in progress: ask for the page in the background every few seconds and swap in the parts marked data-live, so the result shows
    // up without a reload. Stops when the run ends.
    function wireLivePanels() {
        if (!doc.querySelector("[data-live][data-running]")) { return; }
        var tries = 0;
        var timer = window.setInterval(function () {
            if (++tries > 200) { window.clearInterval(timer); return; }
            fetch(location.href, { credentials: "same-origin", headers: { "X-Requested-With": "fetch" } })
                .then(function (r) { return r.ok ? r.text() : null; })
                .then(function (html) {
                    if (!html) { return; }
                    var fresh = new DOMParser().parseFromString(html, "text/html");
                    doc.querySelectorAll("[data-live]").forEach(function (el) {
                        var next = fresh.querySelector("[data-live=\"" + el.getAttribute("data-live") + "\"]");
                        if (next) { el.replaceWith(next); if (window.MatUi) { window.MatUi.refresh(next); } }
                    });
                    if (!doc.querySelector("[data-live][data-running]")) { window.clearInterval(timer); }
                })
                .catch(function () { /* the next try */ });
        }, 3000);
    }

    // ---- Archive numbers: "Next free number" fills the field beside it (with several number ranges the one that is chosen); printing a copy with a number that was just given (the box
    // "give it the next free number") makes the page show it afterwards.
    function wireArchiveNumbers() {
        doc.addEventListener("click", function (event) {
            var button = closest(event.target, "[data-asn-next]");
            if (!button) { return; }
            var field = closest(button, ".mat-field");
            var input = button.hasAttribute("data-asn-target") ? doc.getElementById(button.getAttribute("data-asn-target")) : field && field.querySelector("input");
            if (!input) { return; }
            var range = button.hasAttribute("data-asn-range") ? doc.getElementById(button.getAttribute("data-asn-range")) : null;
            var chosen = range && range.options ? range.options[range.selectedIndex] : null;
            input.value = chosen && chosen.getAttribute("data-next") || button.getAttribute("data-asn-next");
            input.dispatchEvent(new Event("input", { bubbles: true }));
            input.focus();
        });

        doc.addEventListener("submit", function (event) {
            var form = event.target;
            if (!form.matches || !form.matches("[data-stamp-form]")) { return; }
            var assign = form.querySelector("input[name=assign]");
            if (assign && (assign.checked || assign.type === "hidden")) {
                // the PDF opens in a new tab; this page learns about the new number by loading again
                window.setTimeout(function () { window.location.reload(); }, 1500);
            }
        });
    }

    // ---- Appearance page: every choice is applied to the page at once (not saved; Save stores it on the account). A choice of "instance
    // default" previews the default. The attributes are those of the toolkit: data-theme, data-scheme, data-accent.
    function wireAppearancePreview() {
        var form = doc.getElementById("appearance-form");
        if (!form) { return; }

        form.addEventListener("change", function (event) {
            var input = event.target;
            var part = input.getAttribute && input.getAttribute("data-theme-part");
            if (!part) { return; }
            var value = input.hasAttribute("data-preview") ? input.getAttribute("data-preview") : "";
            if (part === "mode") {
                if (value === "light" || value === "dark") { root.setAttribute("data-theme", value); } else { root.removeAttribute("data-theme"); }
            } else if (part === "scheme") {
                if (value) { root.setAttribute("data-scheme", value); } else { root.removeAttribute("data-scheme"); }
            } else if (part === "accent") {
                if (value) { root.setAttribute("data-accent", value); } else { root.removeAttribute("data-accent"); }
            }
        });

        // The browser's own memory (the toolkit's boot script applies it on a page without an account, the sign-in) follows what is saved on the account.
        form.addEventListener("submit", function () {
            function keep(part, key, allowed) {
                var picked = form.querySelector('input[data-theme-part="' + part + '"]:checked');
                var value = picked && picked.value ? picked.getAttribute("data-preview") : "";
                if (value && (!allowed || allowed.indexOf(value) >= 0)) { localStorage.setItem(key, value); } else { localStorage.removeItem(key); }
            }
            try {
                keep("mode", "mat-theme", ["light", "dark"]);
                keep("scheme", "mat-scheme", ["paper", "contrast", "oled"]);
                keep("accent", "mat-accent", null);
            } catch (e) { /* storage unavailable */ }
        });
    }

    // ---- Suggestions for the correspondent of a document: the picker carries data-mp-suggest-doc="<id of the document>"; the names its text suggests are asked
    // for once for all the pickers of the page and handed to the toolkit, which shows them above the list ("Suggestions") and says on the closed field how many there are.
    function suggestCorrespondents(scope) {
        var pickers = Array.prototype.slice.call(scope.querySelectorAll(".mat-picker[data-mp-suggest-doc]"));
        if (pickers.length === 0 || !window.MatUi || !window.MatUi.picker || !window.MatUi.picker.suggest) { return; }
        var ids = pickers.map(function (p) { return p.getAttribute("data-mp-suggest-doc"); }).filter(function (id, i, all) { return all.indexOf(id) === i; });
        fetch("/QuickCreate?handler=SuggestMany&ids=" + ids.join(","), { credentials: "same-origin", headers: { Accept: "application/json" } })
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                if (!data || !data.documents) { return; }
                pickers.forEach(function (p) {
                    var items = data.documents[p.getAttribute("data-mp-suggest-doc")];
                    if (items && items.length) { window.MatUi.picker.suggest(p, items); }
                });
            })
            .catch(function () { /* no suggestions: the list is all there is */ });
    }

    // ---- The value a form posts for a field: of its input, or of the radio button that is chosen.
    function fieldValue(form, name) {
        var field = form.elements.namedItem(name);
        return field ? String(field.value) : "";
    }

    function listOf(value) { return (value || "").split(",").filter(Boolean); }

    // ---- The reasons of the recognition (_FieldReason): a line is about one value. It goes as soon as the field holds another one, and is back with the value.
    function syncReasons(form) {
        form.querySelectorAll("[data-reason]").forEach(function (box) {
            var shown = 0;
            box.querySelectorAll("[data-reason-for]").forEach(function (line) {
                var name = line.getAttribute("data-reason-for");
                var about = line.getAttribute("data-reason-value");
                var value = name ? fieldValue(form, name) : about;
                var holds = line.getAttribute("data-reason-list") === "true" ? listOf(value).indexOf(about) >= 0 : value.trim() === about.trim();
                line.hidden = !holds;
                if (holds) { shown++; }
            });
            box.hidden = shown === 0;
        });
    }

    function wireReasons() {
        ["input", "change"].forEach(function (kind) {
            doc.addEventListener(kind, function (event) {
                var form = event.target && event.target.form;
                if (form) { syncReasons(form); }
            });
        });
        // a browser that comes back to the page fills the fields with what was typed before
        window.addEventListener("pageshow", function () { Array.prototype.forEach.call(doc.forms, syncReasons); });
    }

    // ---- The presets of a recipient (tags, project, storage location) in a form with [data-presets]: another recipient takes back what the one before had
    // brought and brings its own, into what is empty and never against what the person chose (Services/Recognition/RecipientPresets does the same on the server).
    function presetsOf(id) {
        var el = id ? doc.querySelector('[data-recipient-presets] [data-recipient="' + id + '"]') : null;
        return {
            name: el ? el.getAttribute("data-name") : "",
            tags: el ? listOf(el.getAttribute("data-tags")) : [],
            project: el ? el.getAttribute("data-project") || "" : "",
            location: el ? el.getAttribute("data-location") || "" : ""
        };
    }

    // the name of a value a picker or a select offers; null: it does not offer it (a project the person may not see)
    function optionText(field, value) {
        if (!field) { return null; }
        var offered = field.options
            ? Array.prototype.filter.call(field.options, function (o) { return o.value === value; })[0]
            : field.closest(".mat-picker") && Array.prototype.filter.call(field.closest(".mat-picker").querySelectorAll("[data-value]"), function (o) { return o.getAttribute("data-value") === value; })[0];
        return offered ? (offered.querySelector(".mat-picker__name") || offered).textContent.trim() : null;
    }

    function setField(field, value) {
        if (field.value === value) { return; }
        if (field.classList.contains("mat-picker__input")) { window.MatUi.picker.set(field, value); return; }
        field.value = value;
        field.dispatchEvent(new Event("change", { bubbles: true }));
    }

    function presetState(form) {
        if (form._mpPresets) { return form._mpPresets; }
        var el = form.querySelector("[data-presets]");
        if (!el) { return null; }
        function field(kind) { return form.elements.namedItem(el.getAttribute("data-" + kind + "-input")); }
        function says(what) { return el.getAttribute("data-" + what) === "true"; }
        var state = {
            el: el,
            recipient: field("recipient"), tags: field("tags"), project: field("project"), location: field("location"),
            givenTags: listOf(el.getAttribute("data-given-tags")),
            refusedTags: listOf(el.getAttribute("data-refused-tags")),
            givenProject: says("given-project"), keepProject: says("kept-project"),
            givenLocation: says("given-location"), keepLocation: says("kept-location"),
            defaultLocation: el.getAttribute("data-default-location") || "",
            busy: false
        };
        state.lastTags = state.tags ? listOf(state.tags.value) : [];
        form._mpPresets = state;
        return state;
    }

    function givePresets(state) {
        var next = presetsOf(state.recipient.value);
        var brought = [];
        state.busy = true;

        if (state.tags) {
            var tags = listOf(state.tags.value).filter(function (id) { return state.givenTags.indexOf(id) < 0 || next.tags.indexOf(id) >= 0; });
            state.givenTags = state.givenTags.filter(function (id) { return next.tags.indexOf(id) >= 0; });
            next.tags.forEach(function (id) {
                var name = optionText(state.tags, id);
                if (name === null || tags.indexOf(id) >= 0 || state.refusedTags.indexOf(id) >= 0) { return; }
                tags.push(id);
                state.givenTags.push(id);
                brought.push(name);
            });
            setField(state.tags, tags.join(","));
            state.lastTags = tags;
        }

        if (state.project && !state.keepProject) {
            if (state.givenProject && state.project.value !== next.project) { setField(state.project, ""); state.givenProject = false; }
            var project = next.project && !state.project.value ? optionText(state.project, next.project) : null;
            if (project !== null) { setField(state.project, next.project); state.givenProject = true; brought.push(project); }
        }

        if (state.location && !state.keepLocation) {
            var place = next.location ? optionText(state.location, next.location) : null; // the document page has an empty choice
            if (place !== null) {
                if (state.location.value !== next.location) { brought.push(place); }
                setField(state.location, next.location);
                state.givenLocation = true;
            } else if (state.givenLocation) {
                setField(state.location, state.defaultLocation);
                state.givenLocation = false;
            }
        }

        state.busy = false;
        var words = doc.querySelector("[data-recipient-presets]");
        state.el.textContent = brought.length
            ? (words.getAttribute("data-t-given") || "{0}: {1}").replace("{0}", function () { return next.name; }).replace("{1}", function () { return brought.join(", "); })
            : "";
    }

    // what the person changes in the other fields is theirs: a tag they take off does not come back, a project or a location they choose stays
    function keepChoice(state, field) {
        if (field === state.tags) {
            var tags = listOf(field.value);
            state.lastTags.forEach(function (id) {
                if (tags.indexOf(id) >= 0) { return; }
                state.givenTags = state.givenTags.filter(function (given) { return given !== id; });
                state.refusedTags.push(id);
            });
            state.refusedTags = state.refusedTags.filter(function (id) { return tags.indexOf(id) < 0; });
            state.lastTags = tags;
        } else if (field === state.project) {
            state.keepProject = true;
        } else if (field === state.location) {
            state.keepLocation = true;
        }
    }

    function wirePresets() {
        doc.addEventListener("change", function (event) {
            var form = event.target && event.target.form;
            var state = form ? presetState(form) : null;
            if (!state || state.busy) { return; }
            if (event.target === state.recipient) { givePresets(state); } else { keepChoice(state, event.target); }
        });
    }

    // The fields of a document as they are when the form comes into the page.
    function readForms(scope) {
        scope.querySelectorAll("form").forEach(function (form) { syncReasons(form); presetState(form); });
    }

    // ---- What the other scripts of the app (viewer, drop, scanner, inbox ...) need from the page: an icon of the inlined sprite, a text of the page, and the
    // work on the fields of a document that came into the page later.
    function icon(name) {
        var prefix = doc.getElementById("mat-il-" + name) ? "mat-il-" : "mat-i-";
        return '<svg class="mat-icon" aria-hidden="true" focusable="false"><use href="#' + prefix + name + '"></use></svg>';
    }

    window.MatPaper = {
        icon: icon,
        text: text,
        set: setField,
        refresh: function (scope) {
            window.MatUi.refresh(scope);
            suggestCorrespondents(scope);
            readForms(scope);
        }
    };

    // ---- A page that waits for something elsewhere (the code of MatCloud waiting for its confirmation) looks again after a few seconds, unless a field has the focus.
    function wireReloadAfter() {
        var el = doc.querySelector("[data-reload-after]");
        if (!el) { return; }
        var seconds = parseInt(el.getAttribute("data-reload-after"), 10) || 3;
        setTimeout(function () { if (!doc.activeElement || doc.activeElement === doc.body) { location.reload(); } }, seconds * 1000);
    }

    function init() {
        cleanHandlerFromAddress();
        wireBusyForms();
        wireRowLinks();
        wireAutoSubmit();
        wireTabs();
        wireLivePanels();
        noGestureZoom();
        wireDownloadLinks();
        wireArchiveNumbers();
        wireAppearancePreview();
        suggestCorrespondents(doc);
        readForms(doc);
        wireReasons();
        wirePresets();
        wireReloadAfter();
        registerServiceWorker();
    }

    if (doc.readyState === "loading") {
        doc.addEventListener("DOMContentLoaded", init);
    } else {
        init();
    }
})();
