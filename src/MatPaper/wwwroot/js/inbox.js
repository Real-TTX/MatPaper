// The inbox (Pages/Inbox): what the toolkit does not bring.
//
//  - the forms of the cards and of the selection are sent in the background: what is done leaves the list, what was typed into the other cards stays. An
//    answer that is no answer (the sign-in page after a long break) sends the form the ordinary way;
//  - the documents of the page are asked for while it is looked at, often while a text is still being read: only the card of one that is ready, or that was
//    recognised again in the background, is drawn anew, with what the person changed in it;
//  - phones: project, tags and filing sit behind "More fields" (data-inbox-more), which names what is set there;
//  - the selection: the toolkit (data-selectable) ticks, counts, marks the cards (data-select-item) and shows the bar; this adds the rest of the list behind
//    the page, the ticked cards that were changed, and the label of the button that opens the values for the selection.
(function () {
    "use strict";

    var doc = document;
    var KEPT = "mp-inbox-message";
    var list = doc.querySelector("[data-inbox]");

    // a message of the page before: its last card was done, so the page was loaded again
    try {
        var kept = JSON.parse(sessionStorage.getItem(KEPT) || "null");
        sessionStorage.removeItem(KEPT);
        if (kept) { window.MatUi.toast(kept.text, { tone: kept.tone }); }
    } catch (e) { /* storage unavailable */ }

    if (!list) { return; }

    var box = list.closest("[data-selectable]");
    var bulk = doc.getElementById("inbox-bulk");

    function cards() { return Array.prototype.slice.call(list.querySelectorAll(".mp-inbox-item")); }
    function cardOf(id) { return list.querySelector('.mp-inbox-item[data-doc-id="' + id + '"]'); }
    function formOf(card) { return card.querySelector(".mp-inbox-form"); }

    // ---- What a card holds, by the names of its fields, and whether that is still what the server drew
    function read(form) {
        var values = {};
        Array.prototype.forEach.call(form.elements, function (el) {
            if (!el.name || (el.type === "radio" && !el.checked)) { return; }
            values[el.name] = el.value;
        });
        return values;
    }

    // the same as the server drew it: the browser may have filled a field again with what was typed before the page was loaded
    function drawn(form) {
        var values = {};
        Array.prototype.forEach.call(form.elements, function (el) {
            if (!el.name || (el.type === "radio" && !el.defaultChecked)) { return; }
            var option = el.options && (Array.prototype.filter.call(el.options, function (o) { return o.defaultSelected; })[0] || el.options[0]);
            values[el.name] = el.options ? (option ? option.value : "") : el.type === "radio" ? el.value : el.defaultValue;
        });
        return values;
    }

    function changes(card) {
        var form = formOf(card), changed = {};
        if (!form) { return changed; }
        var now = read(form), before = drawn(form);
        Object.keys(now).forEach(function (name) { if (now[name] !== before[name]) { changed[name] = { from: before[name], to: now[name] }; } });
        return changed;
    }

    // What was changed in a card goes into the new one that takes its place: the recipient first, it brings its presets. Of the tags only those put on or taken
    // off, the new card may have others that were recognised meanwhile.
    function carry(changed, form) {
        Object.keys(changed).sort(function (a, b) { return (b === "RecipientId") - (a === "RecipientId"); }).forEach(function (name) {
            var field = form.elements.namedItem(name), value = changed[name].to;
            if (!field) { return; }
            if (name === "TagIds") {
                var from = changed[name].from.split(","), to = value.split(",");
                value = field.value.split(",").filter(function (id) { return from.indexOf(id) < 0 || to.indexOf(id) >= 0; })
                    .concat(to.filter(function (id) { return from.indexOf(id) < 0; }))
                    .filter(function (id, i, ids) { return id && ids.indexOf(id) === i; }).join(",");
            }
            // (a group of radio buttons takes the value itself)
            if (field instanceof RadioNodeList) { field.value = value; } else { window.MatPaper.set(field, value); }
        });
    }

    // ---- "More fields" says what is set behind it
    function nameMore(form) {
        var out = form.querySelector("[data-inbox-more-set]");
        if (!out) { return; }
        var values = read(form), parts = [];
        if (form.querySelector(".mp-inbox-more .is-unsure:not([hidden])")) { parts.push(out.getAttribute("data-t-check")); }
        if (values.ProjectId) { parts.push(out.getAttribute("data-t-project")); }
        var tags = (values.TagIds || "").split(",").filter(Boolean).length;
        if (tags) { parts.push(out.getAttribute(tags === 1 ? "data-t-tag" : "data-t-tags").replace("{0}", String(tags))); }
        out.textContent = parts.join(" · ");
    }

    list.addEventListener("click", function (event) {
        var toggle = event.target.closest("[data-inbox-more]");
        if (!toggle) { return; }
        var open = toggle.closest(".mp-inbox-item").classList.toggle("is-expanded");
        toggle.setAttribute("aria-expanded", open ? "true" : "false");
    });
    // after the listeners of the document, which hide a reason and swap the presets
    list.addEventListener("change", function (event) {
        var form = event.target.form;
        if (form && form.matches(".mp-inbox-form")) { window.setTimeout(function () { nameMore(form); }, 0); }
    });
    window.addEventListener("pageshow", function () { cards().map(formOf).filter(Boolean).forEach(nameMore); });

    // ---- One card, drawn again: its tick, whether it is unfolded, the focus and - unless the server has it already - what the person changed in it stay
    function redraw(id, keepChanges) {
        // somebody chooses from a list in it: later
        var card = cardOf(id);
        if (!card || card.querySelector('.mat-picker__trigger[aria-expanded="true"]')) { return Promise.resolve(null); }
        var url = new URL(location.href);
        url.searchParams.set("handler", "Row");
        url.searchParams.set("id", id);
        return fetch(url, { credentials: "same-origin", headers: { "X-Requested-With": "fetch" } }).then(function (r) {
            if (r.status === 404) { remove([id]); return null; }
            if (!r.ok || r.redirected) { throw new Error("card"); }
            return r.text();
        }).then(function (html) {
            var old = cardOf(id);
            if (!html || !old) { return null; }
            var next = new DOMParser().parseFromString(html, "text/html").querySelector(".mp-inbox-item");
            if (!next) { return null; }
            next = doc.importNode(next, true);
            var typed = keepChanges ? changes(old) : {};
            var tick = old.querySelector("[data-select-row]");
            var active = old.contains(doc.activeElement) ? doc.activeElement : null;
            var caret = active && active.classList.contains("mp-inbox-item__title") ? active.selectionStart : null;
            var form = formOf(next);
            if (tick && tick.checked) { next.querySelector("[data-select-row]").checked = true; }
            if (old.classList.contains("is-expanded")) {
                next.classList.add("is-expanded");
                next.querySelector("[data-inbox-more]").setAttribute("aria-expanded", "true");
            }
            // why the last action failed stays until the next one
            var alerts = Array.prototype.slice.call(old.querySelectorAll("[data-inbox-alert]"));
            old.replaceWith(next);
            alerts.reverse().forEach(function (alert) { next.querySelector(".mat-card__body").prepend(alert); });
            window.MatPaper.refresh(next);
            if (form) { carry(typed, form); nameMore(form); }
            if (active) {
                var back = (active.id && doc.getElementById(active.id)) || next.querySelector(".mp-inbox-item__title");
                back.focus({ preventScroll: true });
                if (typeof caret === "number") { back.setSelectionRange(caret, caret); }
            }
            retick();
            return next;
        });
    }

    // the toolkit counts and marks when a tick changes
    function retick() {
        var first = box.querySelector("input[data-select-row]");
        if (first) { first.dispatchEvent(new Event("change", { bubbles: true })); }
    }

    function remove(ids) {
        var all = cards();
        var going = ids.map(cardOf).filter(Boolean);
        if (!going.length) { return; }
        var focused = going.some(function (card) { return card.contains(doc.activeElement); }) || (bulk && bulk.contains(doc.activeElement));
        var after = all.slice(all.indexOf(going[0])).concat(all.slice(0, all.indexOf(going[0])).reverse()).filter(function (card) { return going.indexOf(card) < 0; })[0];
        going.forEach(function (card) { card.remove(); });
        if (!cards().length) { location.reload(); return; }
        retick();
        if (after && focused) { (after.querySelector(".mp-inbox-item__actions .mat-btn:not([disabled])") || after).focus(); }
    }

    // ---- The counts beside the list follow what the server says: the toolbar, the menu, the selection of everything
    function recount(answer) {
        var info = box.querySelector(".mat-toolbar__info");
        if (info) { info.textContent = answer.totalText; }
        doc.querySelectorAll('.mat-nav__item[href="/Inbox"] .mat-nav__badge').forEach(function (badge) {
            badge.hidden = answer.waiting === 0;
            if (badge.firstChild) { badge.firstChild.nodeValue = answer.waiting > 99 ? "99+" : String(answer.waiting); }
        });
        selection.total(answer.total);
    }

    // ---- A message that stays: at the card it is about, or above the list
    function complain(card, text, tone) {
        clearComplaint(card);
        var alert = doc.createElement("div");
        alert.className = "mat-alert mat-alert--" + tone;
        alert.setAttribute("role", "alert");
        alert.setAttribute("data-inbox-alert", "");
        alert.innerHTML = window.MatPaper.icon(tone === "danger" ? "x-circle" : "alert") + '<div class="mat-alert__body"></div>';
        alert.querySelector(".mat-alert__body").textContent = text;
        if (card) { card.querySelector(".mat-card__body").prepend(alert); } else { list.before(alert); }
        alert.scrollIntoView({ block: "nearest" });
    }

    function clearComplaint(card) {
        (card || box).querySelectorAll("[data-inbox-alert]").forEach(function (el) { el.remove(); });
    }

    // ---- Sending in the background
    function send(event, card, more) {
        var form = event.target, submitter = event.submitter;
        if (event.defaultPrevented) { return; }
        event.preventDefault();
        if (form._mpSending) { return; }
        form._mpSending = true;
        if (submitter) { submitter.classList.add("is-loading"); submitter.setAttribute("aria-busy", "true"); }

        var extra = (submitter && submitter.name ? [[submitter.name, submitter.value]] : []).concat(more || []);
        var body = new URLSearchParams(new FormData(form));
        extra.forEach(function (pair) { body.append(pair[0], pair[1]); });

        var leaving = false;
        // not form.action: the buttons of the selection are called "action"
        fetch(form.getAttribute("action"), { method: "POST", credentials: "same-origin", headers: { "X-Requested-With": "fetch", Accept: "application/json" }, body: body })
            .then(function (r) {
                if (r.ok && (r.headers.get("Content-Type") || "").indexOf("application/json") >= 0) { return r.json().then(function (answer) { return settle(answer, card); }); }
                // no answer for a script: let the browser send the form and show what comes
                extra.forEach(function (pair) {
                    var input = doc.createElement("input");
                    input.type = "hidden"; input.name = pair[0]; input.value = pair[1];
                    form.appendChild(input);
                });
                leaving = true;
                form.submit();
            })
            .catch(function () { complain(card, list.getAttribute("data-t-offline"), "danger"); })
            .then(function () {
                if (leaving) { return; }
                form._mpSending = false;
                if (submitter) { submitter.classList.remove("is-loading"); submitter.removeAttribute("aria-busy"); }
            });
    }

    function settle(answer, card) {
        var good = answer.tone === "success" || answer.tone === "info";
        clearComplaint(card);
        if (!card && answer.gone.length) { selection.clear(); }
        if (answer.gone.length && cards().every(function (c) { return answer.gone.indexOf(Number(c.getAttribute("data-doc-id"))) >= 0; })) {
            // the page is worked through: the next one, or the empty inbox
            try { if (answer.text) { sessionStorage.setItem(KEPT, JSON.stringify({ text: answer.text, tone: good ? answer.tone : "warning" })); } } catch (e) { /* storage unavailable */ }
            location.reload();
            return null;
        }
        remove(answer.gone);
        recount(answer);
        // a document that was taken over tells about the others like it
        soon = 3;
        if (answer.text && good) { window.MatUi.toast(answer.text, { tone: answer.tone === "info" ? undefined : answer.tone }); }
        else if (answer.text) { complain(card && card.isConnected ? card : null, answer.text, answer.tone); }
        // what was typed into the cards of a selection is saved by now, but not in the one card an action was for, and in none that is being processed
        return Promise.all(answer.changed.filter(cardOf).map(function (id) { return redraw(id, !!card || cardOf(id).getAttribute("data-ocr") === "pending"); })).then(poll);
    }

    list.addEventListener("submit", function (event) { send(event, event.target.closest(".mp-inbox-item")); });

    // ---- What happens to the documents in the background
    var OFTEN = 3000, SELDOM = 20000;
    var timer = 0, busy = false, soon = 0;

    function isPending(card) { return card.getAttribute("data-ocr") === "pending"; }

    function poll() {
        window.clearTimeout(timer);
        if (doc.hidden || !cards().length) { return; }
        var often = busy || soon-- > 0 || cards().some(isPending);
        timer = window.setTimeout(ask, often ? OFTEN : SELDOM);
    }
    doc.addEventListener("visibilitychange", poll);

    function ask() {
        var ids = cards().map(function (card) { return card.getAttribute("data-doc-id"); });
        fetch("/Inbox?handler=Status&" + ids.map(function (id) { return "ids=" + encodeURIComponent(id); }).join("&"), { credentials: "same-origin", headers: { Accept: "application/json" } })
            .then(function (r) { return r.ok && !r.redirected ? r.json() : Promise.reject(new Error("status")); })
            .then(function (rows) {
                busy = rows.some(function (r) { return r.busy; });
                return Promise.all(ids.map(function (id) {
                    var card = cardOf(id), now = rows.filter(function (r) { return String(r.id) === id; })[0];
                    // a document the answer does not name is gone (deleted, given to somebody else): its card is asked for once more and goes
                    if (!card || (now && now.version === card.getAttribute("data-version"))) { return null; }
                    if (isPending(card)) { return now && now.state === "pending" ? null : redraw(id, true).then(announce); }
                    // nobody's field changes under their hands
                    return card.contains(doc.activeElement) && doc.activeElement.matches("input, select, textarea") ? null : redraw(id, true);
                }));
            })
            .catch(function () { /* the next try */ })
            .then(poll);
    }

    function announce(card) {
        var live = doc.getElementById("inbox-live"), title = card && card.querySelector(".mp-inbox-item__title");
        if (title) { live.textContent = live.getAttribute("data-t-ready").replace("{0}", function () { return title.value || title.textContent; }); }
    }

    // ---- The selection
    var selection = (function () {
        var bar = bulk && bulk.querySelector("[data-bulk-bar]");
        if (!bar) { return { total: function () { }, clear: function () { } }; }

        var allButton = doc.getElementById("inbox-select-matching");
        var allFlag = doc.getElementById("inbox-all-matching");
        var count = bar.querySelector("[data-bulk-count]");
        var total = parseInt(allButton.getAttribute("data-total"), 10) || 0;
        var most = parseInt(allButton.getAttribute("data-most"), 10) || 0;

        function rows() { return Array.prototype.slice.call(box.querySelectorAll("input[data-select-row]")); }
        function all() { return allFlag.value === "true"; }

        // runs after the toolkit has ticked and counted
        function refresh() {
            var here = rows();
            var ticked = here.filter(function (r) { return r.checked; }).length;
            if (ticked < here.length) { allFlag.value = "false"; }
            if (all() && count) { count.textContent = String(Math.min(total, most)); }
            // the whole page is ticked and there is more behind it
            allButton.hidden = !(here.length > 0 && ticked === here.length && total > here.length);
            allButton.textContent = all()
                ? allButton.getAttribute("data-t-page")
                : allButton.getAttribute(total > most ? "data-t-some" : "data-t-all").replace("{0}", String(Math.min(total, most))).replace("{1}", String(total));
        }

        doc.addEventListener("change", function (event) {
            var t = event.target;
            if (t && t.matches && t.matches("input[data-select-row], input[data-select-all]")) { refresh(); }
        });
        allButton.addEventListener("click", function () {
            allFlag.value = all() ? "false" : "true";
            if (!all() && count) { count.textContent = String(rows().filter(function (r) { return r.checked; }).length); }
            refresh();
        });

        // the values to set for the selection: the button says how many are set
        var dialog = doc.getElementById("inbox-bulk-dialog");
        var openButton = doc.getElementById("inbox-bulk-open");
        function nameValues() {
            var set = 0;
            dialog.querySelectorAll(".mat-picker__input").forEach(function (input) { if (input.value !== "") { set++; } });
            var label = openButton.getAttribute("data-t-label");
            openButton.querySelector("span").textContent = set > 0 ? label.replace(" …", "") + " (" + set + ")" : label;
        }
        dialog.addEventListener("close", nameValues);

        // the ticked cards that were changed in the list go along, each with all its fields: "edits[0].title" ...
        bulk.addEventListener("submit", function (event) {
            var more = [];
            cards().filter(function (card) {
                var tick = card.querySelector("[data-select-row]");
                return tick && tick.checked && Object.keys(changes(card)).length > 0;
            }).forEach(function (card, i) {
                var values = read(formOf(card));
                Object.keys(values).forEach(function (name) { if (name !== "__RequestVerificationToken") { more.push(["edits[" + i + "]." + name, values[name]]); } });
            });
            send(event, null, more);
        });

        refresh();
        return {
            total: function (n) { total = n; refresh(); },
            // what was set for a selection was for that selection
            clear: function () {
                allFlag.value = "false";
                dialog.querySelectorAll(".mat-picker").forEach(function (picker) { window.MatUi.picker.set(picker, ""); });
                nameValues();
            }
        };
    })();

    poll();
})();
