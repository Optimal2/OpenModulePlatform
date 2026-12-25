// File: OpenModulePlatform.Web.Shared/wwwroot/js/omp-datetime.js
// Shared date & time picker: progressive enhancement over a plain input.
// Pages write <input data-omp-datetime="date|time|datetime" name="..."
// value="ISO"> and the enhancement moves the name to a hidden input that
// keeps the canonical ISO value, turns the visible input into a masked
// digit-by-digit field, and adds a popup with a calendar and a time grid.
// Values are calendar text in the configured zone. UTC Date objects below
// are calendar arithmetic carriers, never persisted instants.
(function () {
    "use strict";

    var texts = (document.documentElement.lang || "").toLowerCase().indexOf("sv") === 0
        ? { time: "Tid", clear: "Rensa", reset: "Återställ", now: "Nu", today: "Idag", toToday: "I dag", toTodayAria: "Sätt slutdatum till i dag", week: "v.", open: "Öppna kalendern", close: "Stäng kalendern", year: "åååå", presets: "Snabbalternativ", confirm: "Tillämpa", cancel: "Avbryt", dayBack: "En dag tidigare", dayForward: "En dag senare", unsaved: "Du har osparade ändringar.", save: "Spara", discard: "Spara inte", keepEditing: "Fortsätt redigera", timeDone: "Klar" }
        : { time: "Time", clear: "Clear", reset: "Reset", now: "Now", today: "Today", toToday: "Today", toTodayAria: "Set end date to today", week: "wk", open: "Open the calendar", close: "Close the calendar", year: "yyyy", presets: "Quick picks", confirm: "Apply", cancel: "Cancel", dayBack: "One day earlier", dayForward: "One day later", unsaved: "You have unsaved changes.", save: "Save", discard: "Don't save", keepEditing: "Continue editing", timeDone: "Done" };

    // The year placeholder follows the page language; its four letters keep
    // the slot positions identical across languages. Segments are digit-index
    // ranges (year, month, day, hour, minute) - the field selects and moves
    // by whole segments like the native datetime input.
    var templates = {
        date: { display: texts.year + "-mm-dd", slots: [0, 1, 2, 3, 5, 6, 8, 9], segments: [[0, 3], [4, 5], [6, 7]] },
        time: { display: "--:--", slots: [0, 1, 3, 4], segments: [[0, 1], [2, 3]] },
        datetime: { display: texts.year + "-mm-dd --:--", slots: [0, 1, 2, 3, 5, 6, 8, 9, 11, 12, 14, 15], segments: [[0, 3], [4, 5], [6, 7], [8, 9], [10, 11]] }
    };

    function segmentAt(st, digitIndex) {
        var segments = st.template.segments;
        for (var i = 0; i < segments.length; i++) {
            if (digitIndex >= segments[i][0] && digitIndex <= segments[i][1]) { return segments[i]; }
        }
        return segments[segments.length - 1];
    }

    var panel = null;
    var panelSizeWatch = null;
    var panelInput = null;
    var panelToggle = null;
    var warnedMissingZone = false;

    // Return a wall-clock carrier so existing UTC-field calendar arithmetic stays
    // independent of both browser DST and the browser's selected time zone.
    // omp-calendar-time-zone lets a page give the picker a business calendar
    // that differs from the presentation zone; formatUtc never reads it.
    function calendarNow(instant) {
        var calendarMeta = document.querySelector('meta[name="omp-calendar-time-zone"]');
        var zone = calendarMeta && (calendarMeta.getAttribute('content') || '').trim();
        var meta = zone ? null : document.querySelector('meta[name="omp-time-zone"]');
        zone = zone || (meta && (meta.getAttribute('content') || '').trim());
        if (!zone) {
            var source = document.querySelector('[data-omp-time-zone]');
            zone = (source && (source.getAttribute('data-omp-time-zone') || '').trim()) || 'UTC';
            if (!warnedMissingZone) {
                console.warn('Missing omp-time-zone metadata; date picker is using ' + zone + '. Include the server time zone in the layout.');
                warnedMissingZone = true;
            }
        }
        var parts = new Intl.DateTimeFormat('en-GB-u-ca-iso8601-nu-latn', {
            timeZone: zone, year: 'numeric', month: '2-digit', day: '2-digit',
            hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23'
        }).formatToParts(instant || new Date());
        var values = {};
        parts.forEach(function (part) { values[part.type] = part.value; });
        return new Date(Date.UTC(+values.year, +values.month - 1, +values.day,
            +values.hour, +values.minute, +values.second));
    }

    function pad(value) { return String(value).padStart(2, "0"); }

    function monthNames() {
        var formatter = new Intl.DateTimeFormat(document.documentElement.lang || undefined, { month: "long", timeZone: "UTC" });
        var names = [];
        for (var month = 0; month < 12; month++) {
            names.push(formatter.format(new Date(Date.UTC(2024, month, 1))));
        }
        return names;
    }

    function weekdayNames() {
        var formatter = new Intl.DateTimeFormat(document.documentElement.lang || undefined, { weekday: "short", timeZone: "UTC" });
        var names = [];
        // 2024-01-01 is a Monday.
        for (var day = 1; day <= 7; day++) {
            names.push(formatter.format(new Date(Date.UTC(2024, 0, day))).slice(0, 2));
        }
        return names;
    }

    function isoWeek(date) {
        var utc = new Date(Date.UTC(date.getUTCFullYear(), date.getUTCMonth(), date.getUTCDate()));
        var day = (utc.getUTCDay() + 6) % 7;
        utc.setUTCDate(utc.getUTCDate() - day + 3);
        var firstThursday = new Date(Date.UTC(utc.getUTCFullYear(), 0, 4));
        var firstDay = (firstThursday.getUTCDay() + 6) % 7;
        firstThursday.setUTCDate(firstThursday.getUTCDate() - firstDay + 3);
        return 1 + Math.round((utc - firstThursday) / 604800000);
    }

    function state(input) { return input._ompDatetime; }

    function canonicalFromDigits(st) {
        var d = st.digits;
        if (d.every(function (ch) { return ch === ""; })) { return ""; }
        if (d.some(function (ch) { return ch === ""; })) { return null; }
        if (st.mode !== "date") {
            var clock = st.mode === "time" ? 0 : 8;
            if (+(d[clock] + d[clock + 1]) > 23 || +(d[clock + 2] + d[clock + 3]) > 59) { return null; }
        }
        if (st.mode === "time") { return d[0] + d[1] + ":" + d[2] + d[3]; }
        var date = d[0] + d[1] + d[2] + d[3] + "-" + d[4] + d[5] + "-" + d[6] + d[7];
        var year = +(d[0] + d[1] + d[2] + d[3]);
        var month = +(d[4] + d[5]);
        var day = +(d[6] + d[7]);
        var check = new Date(Date.UTC(year, month - 1, day));
        if (check.getUTCFullYear() !== year || check.getUTCMonth() !== month - 1 || check.getUTCDate() !== day) {
            return null;
        }
        if (st.mode === "date") { return date; }
        return date + "T" + d[8] + d[9] + ":" + d[10] + d[11];
    }

    function digitsFromCanonical(st, value) {
        var digits = value ? value.replace(/[^0-9]/g, "").split("") : [];
        st.digits = st.template.slots.map(function (_, index) { return digits[index] || ""; });
    }

    function render(st) {
        var display = st.template.display.split("");
        st.template.slots.forEach(function (position, index) {
            if (st.digits[index] !== "") { display[position] = st.digits[index]; }
        });
        st.input.value = display.join("");
        // null means partial or impossible (e.g. Feb 30); all-empty is "".
        st.input.classList.toggle("omp-datetime__input--invalid", canonicalFromDigits(st) === null);
        if (st.clear) {
            st.clear.hidden = !(st.digits.some(function (ch) { return ch !== ""; }) || st.hidden.value !== "");
        }
    }

    // The whole segment the cursor sits in is selected, so the field reads
    // as year/month/day/time parts rather than sixteen loose characters.
    function highlight(st) {
        var index = Math.min(st.cursor, st.template.slots.length - 1);
        var segment = segmentAt(st, index);
        var start = st.template.slots[segment[0]];
        var end = st.template.slots[segment[1]] + 1;
        try { st.input.setSelectionRange(start, end); } catch (error) { /* unfocused */ }
    }

    function commit(st) {
        var canonical = canonicalFromDigits(st);
        if (canonical !== null && canonical !== st.hidden.value) {
            st.hidden.value = canonical;
            st.hidden.dispatchEvent(new Event("change", { bubbles: true }));
        }
        render(st);
        if (panelInput === st.input && panel) { renderPanel(st); }
    }

    function slotAllows(st, index, digit) {
        var mode = st.mode;
        var offset = mode === "time" ? -8 : 0;
        var logical = index + (mode === "time" ? 8 : 0);
        var d = function (i) { return st.digits[i + offset] || ""; };
        switch (logical) {
            case 4: return digit <= 1;
            case 5: return d(4) === "1" ? digit <= 2 : (d(4) === "0" ? digit >= 1 : true);
            case 6: return digit <= 3;
            case 7: return d(6) === "3" ? digit <= 1 : (d(6) === "0" ? digit >= 1 : true);
            case 8: return digit <= 2;
            case 9: return d(8) === "2" ? digit <= 3 : true;
            case 10: return digit <= 5;
            default: return true;
        }
    }

    function onKeydown(event) {
        var st = state(event.target);
        if (!st || event.target.disabled) { return; }

        if (event.key >= "0" && event.key <= "9") {
            event.preventDefault();
            if (slotAllows(st, st.cursor, +event.key)) {
                // The highlighted segment is replaced, so its old digits go
                // when its first one is typed. After the last segment is
                // complete the cursor returns to its start for the same reason.
                var typed = segmentAt(st, st.cursor);
                if (st.cursor === typed[0]) {
                    for (var k = typed[0] + 1; k <= typed[1]; k++) { st.digits[k] = ""; }
                }
                st.digits[st.cursor] = event.key;
                st.cursor = st.cursor < st.template.slots.length - 1 ? st.cursor + 1 : typed[0];
                if (st.digits.every(function (ch) { return ch !== ""; })) { commit(st); } else { render(st); }
                highlight(st);
            }
            return;
        }

        if (event.key === "Backspace") {
            // Clears the current segment; on an already empty segment it
            // steps to the previous one instead (native-input feel).
            event.preventDefault();
            var segment = segmentAt(st, st.cursor);
            var hasDigit = false;
            for (var i = segment[0]; i <= segment[1]; i++) { if (st.digits[i] !== "") { hasDigit = true; } }
            if (!hasDigit && segment[0] > 0) {
                segment = segmentAt(st, segment[0] - 1);
            }
            for (var j = segment[0]; j <= segment[1]; j++) { st.digits[j] = ""; }
            st.cursor = segment[0];
            render(st);
            highlight(st);
            return;
        }

        if (event.key === "Delete") {
            event.preventDefault();
            st.digits = st.template.slots.map(function () { return ""; });
            st.cursor = 0;
            st.hidden.value = "";
            st.hidden.dispatchEvent(new Event("change", { bubbles: true }));
            render(st);
            highlight(st);
            return;
        }

        if (event.key === "ArrowLeft") {
            event.preventDefault();
            var current = segmentAt(st, st.cursor);
            if (current[0] > 0) { st.cursor = segmentAt(st, current[0] - 1)[0]; }
            highlight(st);
            return;
        }
        if (event.key === "ArrowRight") {
            event.preventDefault();
            var here = segmentAt(st, st.cursor);
            if (here[1] < st.template.slots.length - 1) { st.cursor = here[1] + 1; }
            highlight(st);
            return;
        }
        if (event.key === "Escape") { digitsFromCanonical(st, st.hidden.value); st.cursor = 0; render(st); closePanel(); return; }
        if (event.key === "Tab" || event.key === "Enter") {
            if (event.key === "Enter") { padSegments(st); commit(st); }
            return;
        }
        if (event.key.length === 1 && !event.ctrlKey && !event.metaKey) { event.preventDefault(); }
    }

    // A single digit in a two-digit part is that number: 2 becomes 02.
    function padSegments(st) {
        st.template.segments.forEach(function (segment) {
            if (segment[1] - segment[0] === 1 && st.digits[segment[0]] !== "" && st.digits[segment[1]] === "") {
                st.digits[segment[1]] = st.digits[segment[0]];
                st.digits[segment[0]] = "0";
                // The part is complete, so the next digit starts it over.
                if (st.cursor === segment[1]) { st.cursor = segment[0]; }
            }
        });
    }

    function onBlurCommit(st) {
        padSegments(st);
        // A field with a default time (the period popup's minute-precision
        // rows) takes it when the day is typed and the time left empty.
        fillDefaultTime(st);
        // A partial entry reverts to the last committed value instead of
        // posting garbage; a complete entry commits.
        if (canonicalFromDigits(st) === null) {
            digitsFromCanonical(st, st.hidden.value);
        }
        commit(st);
    }

    function fillDefaultTime(st) {
        if (!st.defaultTime || st.mode !== "datetime") { return; }
        var dayDone = st.digits.slice(0, 8).every(function (ch) { return ch !== ""; });
        var timeEmpty = st.digits.slice(8).every(function (ch) { return ch === ""; });
        if (dayDone && timeEmpty) {
            setTimePart(st, +st.defaultTime.slice(0, 2), +st.defaultTime.slice(3, 5));
            render(st);
        }
    }

    function setDatePart(st, year, month, day) {
        var text = String(year).padStart(4, "0") + pad(month) + pad(day);
        for (var i = 0; i < 8; i++) { st.digits[i] = text[i]; }
        if (st.mode === "datetime" && st.digits.slice(8).some(function (ch) { return ch === ""; })) {
            st.digits[8] = "0"; st.digits[9] = "0"; st.digits[10] = "0"; st.digits[11] = "0";
        }
        commit(st);
    }

    function setTimePart(st, hour, minute) {
        var offset = st.mode === "time" ? 0 : 8;
        var text = (hour !== null ? pad(hour) : null);
        if (text !== null) { st.digits[offset] = text[0]; st.digits[offset + 1] = text[1]; }
        if (minute !== null) { var mm = pad(minute); st.digits[offset + 2] = mm[0]; st.digits[offset + 3] = mm[1]; }
        if (st.mode === "datetime" && st.digits.slice(0, 8).some(function (ch) { return ch === ""; })) {
            var now = calendarNow();
            var t = String(now.getUTCFullYear()) + pad(now.getUTCMonth() + 1) + pad(now.getUTCDate());
            for (var i = 0; i < 8; i++) { st.digits[i] = t[i]; }
        }
        commit(st);
    }

    function selectedParts(st) {
        var canonical = canonicalFromDigits(st);
        var digits = st.digits;
        return {
            year: digits[0] !== "" && digits[3] !== "" ? +(digits[0] + digits[1] + digits[2] + digits[3]) : null,
            month: st.mode !== "time" && digits[4] !== "" && digits[5] !== "" ? +(digits[4] + digits[5]) : null,
            day: st.mode !== "time" && digits[6] !== "" && digits[7] !== "" ? +(digits[6] + digits[7]) : null,
            hour: st.mode !== "date" ? (function () { var o = st.mode === "time" ? 0 : 8; return digits[o] !== "" && digits[o + 1] !== "" ? +(digits[o] + digits[o + 1]) : null; })() : null,
            minute: st.mode !== "date" ? (function () { var o = st.mode === "time" ? 2 : 10; return digits[o] !== "" && digits[o + 1] !== "" ? +(digits[o] + digits[o + 1]) : null; })() : null,
            complete: canonical !== null && canonical !== ""
        };
    }

    // A "datetime" input starts date-only and flips to full datetime via the
    // Time chip in the panel. Off means the value simply has no time part
    // (midnight); the declared mode never changes, only the working mode.
    function setTimeVisible(st, visible) {
        if (st.declaredMode !== "datetime" || (st.mode === "datetime") === visible) { return; }
        if (visible) {
            st.mode = "datetime";
            st.template = templates.datetime;
            st.digits = st.digits.slice(0, 8).concat(["", "", "", ""]);
            if (st.digits.slice(0, 8).every(function (ch) { return ch !== ""; })) {
                st.digits[8] = "0"; st.digits[9] = "0"; st.digits[10] = "0"; st.digits[11] = "0";
            }
        } else {
            st.mode = "date";
            st.template = templates.date;
            st.digits = st.digits.slice(0, 8);
        }
        st.cursor = Math.min(st.cursor, st.template.slots.length - 1);
        commit(st);
    }

    // Month/year navigation in the panel head: with a complete date already
    // selected, moving the shown month or year moves the DATE with it (day
    // clamped to the target month's length) and commits immediately - no
    // extra day click needed. Without a date it just navigates the view.
    function navigateShown(st, year, month) {
        st.shownYear = year;
        st.shownMonth = month;
        var parts = selectedParts(st);
        if (parts.year !== null && parts.month !== null && parts.day !== null) {
            var maxDay = new Date(Date.UTC(year, month, 0)).getUTCDate();
            setDatePart(st, year, month, Math.min(parts.day, maxDay));
        } else {
            renderPanel(st);
        }
    }

    // A popup hangs from its field's left edge; a field near the right edge
    // of the page would push it past the viewport and give the page a
    // horizontal scroll. The popup is shifted left as far as needed, but
    // never past the left edge of the page.
    // The caret (the bubble's tip) aims at the point the popup carries in
    // _ompCaretX (the field's calendar glyph), from wherever the popup ended
    // up, so a popup moved along the row still points at its own field.
    function aimCaret(popup) {
        if (typeof popup._ompCaretX !== "function") { return; }
        var rect = popup.getBoundingClientRect();
        var x = popup._ompCaretX() - rect.left;
        popup.style.setProperty("--omp-caret-left", Math.min(Math.max(x, 16), Math.max(16, rect.width - 16)) + "px");
    }

    function keepInViewport(popup) {
        // Measured from its natural place (the left the popup asked for in
        // _ompBaseLeft), so a popup that was shifted for a narrower page can
        // move back when the page widens.
        popup.style.left = (popup._ompBaseLeft || 0) + "px";
        var rect = popup.getBoundingClientRect();
        // A popup that may still grow to the right (the period popup's time
        // column, folded until a field is clicked) is placed with that room
        // counted in, so it does not move when the column opens.
        var growth = typeof popup._ompGrowth === "function" ? popup._ompGrowth() : 0;
        var width = rect.width + growth;
        var right = rect.right + growth;
        var limit = document.documentElement.clientWidth - 8;
        if (right <= limit) { aimCaret(popup); return; }
        // First choice: hang from the field's right edge instead, so the
        // popup still visibly belongs to its field rather than to whatever
        // sits to the left of it. Otherwise shift just far enough.
        var host = popup.offsetParent || popup.parentElement;
        var hostRect = host ? host.getBoundingClientRect() : rect;
        var endLeft = hostRect.width - width;
        if (host && hostRect.right <= limit && hostRect.left + endLeft >= 8) {
            popup.style.left = endLeft + "px";
        } else {
            var overflow = right - limit;
            popup.style.left = ((popup._ompBaseLeft || 0) - Math.min(overflow, Math.max(0, rect.left - 8))) + "px";
        }
        aimCaret(popup);
    }

    // A popup that changes size after it opened (fonts settling, the
    // calendar growing a row, the rail wrapping) is placed again.
    function watchSize(popup) {
        if (typeof ResizeObserver !== "function") { return null; }
        var observer = new ResizeObserver(function () { keepInViewport(popup); });
        observer.observe(popup);
        return observer;
    }

    // A page that changes width under an open popup (a zoom, a window
    // resized) gets the popup placed again.
    window.addEventListener("resize", function () {
        if (panel) { keepInViewport(panel); }
        if (rangePanel) { keepInViewport(rangePanel); }
    });

    function closePanel() {
        if (panelSizeWatch) { panelSizeWatch.disconnect(); panelSizeWatch = null; }
        if (panel) { panel.remove(); panel = null; panelInput = null; }
        if (panelToggle) {
            panelToggle.classList.remove("omp-datetime__toggle--open");
            panelToggle.setAttribute("aria-label", texts.open);
            panelToggle = null;
        }
    }

    function renderPanel(st) {
        if (!panel) { return; }
        panel.textContent = "";
        var parts = selectedParts(st);
        var now = calendarNow();
        var shownYear = st.shownYear;
        var shownMonth = st.shownMonth;

        if (st.mode !== "time") {
            var cal = document.createElement("div");
            cal.className = "omp-datetime-panel__calendar";

            var head = document.createElement("div");
            head.className = "omp-datetime-panel__head";
            var prev = document.createElement("button");
            prev.type = "button"; prev.className = "omp-datetime-panel__step"; prev.textContent = "‹";
            prev.addEventListener("click", function () {
                var month = st.shownMonth - 1;
                var year = st.shownYear;
                if (month < 1) { month = 12; year -= 1; }
                navigateShown(st, year, month);
            });
            var monthSelect = document.createElement("select");
            monthSelect.className = "omp-datetime-panel__select";
            monthNames().forEach(function (name, index) {
                var option = document.createElement("option");
                option.value = String(index + 1); option.textContent = name; option.selected = index + 1 === shownMonth;
                monthSelect.appendChild(option);
            });
            monthSelect.addEventListener("change", function () { navigateShown(st, st.shownYear, +monthSelect.value); });
            var yearSelect = document.createElement("select");
            yearSelect.className = "omp-datetime-panel__select";
            for (var y = shownYear - 12; y <= shownYear + 12; y++) {
                var yearOption = document.createElement("option");
                yearOption.value = String(y); yearOption.textContent = String(y); yearOption.selected = y === shownYear;
                yearSelect.appendChild(yearOption);
            }
            yearSelect.addEventListener("change", function () { navigateShown(st, +yearSelect.value, st.shownMonth); });
            var next = document.createElement("button");
            next.type = "button"; next.className = "omp-datetime-panel__step"; next.textContent = "›";
            next.addEventListener("click", function () {
                var month = st.shownMonth + 1;
                var year = st.shownYear;
                if (month > 12) { month = 1; year += 1; }
                navigateShown(st, year, month);
            });
            head.append(prev, monthSelect, yearSelect, next);
            cal.appendChild(head);

            var grid = document.createElement("div");
            grid.className = "omp-datetime-panel__grid";
            var weekHead = document.createElement("span");
            weekHead.className = "omp-datetime-panel__weekno";
            weekHead.textContent = texts.week;
            grid.appendChild(weekHead);
            weekdayNames().forEach(function (name) {
                var label = document.createElement("span");
                label.className = "omp-datetime-panel__weekday";
                label.textContent = name;
                grid.appendChild(label);
            });

            var first = new Date(Date.UTC(shownYear, shownMonth - 1, 1));
            var startOffset = (first.getUTCDay() + 6) % 7;
            var cursor = new Date(Date.UTC(shownYear, shownMonth - 1, 1 - startOffset));
            for (var week = 0; week < 6; week++) {
                var weekCell = document.createElement("span");
                weekCell.className = "omp-datetime-panel__weekno";
                weekCell.textContent = String(isoWeek(cursor));
                grid.appendChild(weekCell);
                for (var dayIndex = 0; dayIndex < 7; dayIndex++) {
                    (function (cellDate) {
                        var button = document.createElement("button");
                        button.type = "button";
                        button.className = "omp-datetime-panel__day";
                        button.textContent = String(cellDate.getUTCDate());
                        if (cellDate.getUTCMonth() !== shownMonth - 1) { button.classList.add("omp-datetime-panel__day--outside"); }
                        if (cellDate.getUTCFullYear() === now.getUTCFullYear() && cellDate.getUTCMonth() === now.getUTCMonth() && cellDate.getUTCDate() === now.getUTCDate()) {
                            button.classList.add("omp-datetime-panel__day--today");
                        }
                        if (parts.year === cellDate.getUTCFullYear() && parts.month === cellDate.getUTCMonth() + 1 && parts.day === cellDate.getUTCDate()) {
                            button.classList.add("omp-datetime-panel__day--selected");
                        }
                        button.addEventListener("click", function () {
                            st.shownYear = cellDate.getUTCFullYear();
                            st.shownMonth = cellDate.getUTCMonth() + 1;
                            setDatePart(st, cellDate.getUTCFullYear(), cellDate.getUTCMonth() + 1, cellDate.getUTCDate());
                        });
                        grid.appendChild(button);
                    })(new Date(cursor));
                    cursor.setUTCDate(cursor.getUTCDate() + 1);
                }
            }
            cal.appendChild(grid);
            panel.appendChild(cal);
        }

        if (st.mode !== "date") {
            var time = document.createElement("div");
            time.className = "omp-datetime-panel__time";
            var timeTitle = document.createElement("div");
            timeTitle.className = "omp-datetime-panel__time-title";
            timeTitle.textContent = texts.time;
            time.appendChild(timeTitle);

            var hours = document.createElement("div");
            hours.className = "omp-datetime-panel__hours";
            for (var hour = 0; hour < 24; hour++) {
                (function (value) {
                    var button = document.createElement("button");
                    button.type = "button";
                    button.className = "omp-datetime-panel__cell";
                    button.textContent = pad(value);
                    if (parts.hour === value) { button.classList.add("omp-datetime-panel__cell--selected"); }
                    button.addEventListener("click", function () { setTimePart(st, value, parts.minute === null ? 0 : null); });
                    hours.appendChild(button);
                })(hour);
            }
            time.appendChild(hours);

            var minutes = document.createElement("div");
            minutes.className = "omp-datetime-panel__minutes";
            var minuteValues = [];
            for (var m = 0; m < 60; m += 5) { minuteValues.push(m); }
            // The exact selected minute always appears, even off the 5-step
            // grid, so the picker never hides the current value.
            if (parts.minute !== null && minuteValues.indexOf(parts.minute) < 0) {
                minuteValues.push(parts.minute);
                minuteValues.sort(function (a, b) { return a - b; });
            }
            minuteValues.forEach(function (value) {
                var button = document.createElement("button");
                button.type = "button";
                button.className = "omp-datetime-panel__cell";
                button.textContent = ":" + pad(value);
                if (parts.minute === value) { button.classList.add("omp-datetime-panel__cell--selected"); }
                button.addEventListener("click", function () { setTimePart(st, parts.hour === null ? 0 : null, value); });
                minutes.appendChild(button);
            });
            time.appendChild(minutes);
            panel.appendChild(time);
        }

        var footer = document.createElement("div");
        footer.className = "omp-datetime-panel__footer";
        if (st.declaredMode === "datetime") {
            var timeChip = document.createElement("button");
            timeChip.type = "button";
            timeChip.className = "omp-datetime-panel__action";
            if (st.mode === "datetime") { timeChip.classList.add("omp-datetime-panel__action--on"); }
            timeChip.setAttribute("aria-pressed", st.mode === "datetime" ? "true" : "false");
            timeChip.textContent = texts.time;
            timeChip.addEventListener("click", function () { setTimeVisible(st, st.mode !== "datetime"); });
            footer.appendChild(timeChip);
        }
        var clear = document.createElement("button");
        clear.type = "button"; clear.className = "omp-datetime-panel__action"; clear.textContent = texts.clear;
        clear.addEventListener("click", function () {
            st.digits = st.template.slots.map(function () { return ""; });
            st.cursor = 0;
            st.hidden.value = "";
            st.hidden.dispatchEvent(new Event("change", { bubbles: true }));
            render(st);
            renderPanel(st);
        });
        var nowButton = document.createElement("button");
        nowButton.type = "button"; nowButton.className = "omp-datetime-panel__action"; nowButton.textContent = st.mode === "date" ? texts.today : texts.now;
        nowButton.addEventListener("click", function () {
            var current = calendarNow();
            st.shownYear = current.getUTCFullYear();
            st.shownMonth = current.getUTCMonth() + 1;
            if (st.mode === "time") {
                setTimePart(st, current.getUTCHours(), current.getUTCMinutes());
            } else {
                setDatePart(st, current.getUTCFullYear(), current.getUTCMonth() + 1, current.getUTCDate());
                if (st.mode === "datetime") { setTimePart(st, current.getUTCHours(), current.getUTCMinutes()); }
            }
        });
        // Reset restores the value from when the panel was opened, so a
        // series of exploratory clicks can be undone in one step.
        var reset = document.createElement("button");
        reset.type = "button"; reset.className = "omp-datetime-panel__action"; reset.textContent = texts.reset;
        // Nothing to undo until the value differs from when the panel opened.
        reset.disabled = st.hidden.value === st.openSnapshot;
        reset.addEventListener("click", function () {
            if (st.declaredMode === "datetime") {
                var stamp = st.openSnapshot || "";
                setTimeVisible(st, stamp.indexOf("T") >= 0 && !/T00:00$/.test(stamp));
            }
            if (st.hidden.value !== st.openSnapshot) {
                st.hidden.value = st.openSnapshot;
                st.hidden.dispatchEvent(new Event("change", { bubbles: true }));
            }
            digitsFromCanonical(st, st.openSnapshot);
            st.cursor = 0;
            render(st);
            renderPanel(st);
        });
        footer.append(clear, reset, nowButton);
        panel.appendChild(footer);

        // The caret sits under the field's toggle icon so the panel reads
        // as a speech bubble anchored to it. In wide fields the icon can
        // sit past the panel's width, so slide the panel toward the icon
        // first (never past the wrapper's edges) and aim the caret at the
        // icon from wherever the panel ended up. Runs on every render
        // because toggling the time block changes the panel's width.
        var toggleCenter = st.toggle.offsetLeft + st.toggle.offsetWidth / 2;
        var maxLeft = Math.max(0, st.wrapper.offsetWidth - panel.offsetWidth);
        var left = Math.min(Math.max(toggleCenter + 20 - panel.offsetWidth, 0), maxLeft);
        panel.style.left = left + "px";
        panel._ompBaseLeft = left;
        panel._ompCaretX = function () {
            var r = st.toggle.getBoundingClientRect();
            return r.left + r.width / 2;
        };
        panel.style.setProperty("--omp-caret-left", Math.max(toggleCenter - left, 16) + "px");
    }

    function openPanel(st) {
        closePanel();
        var parts = selectedParts(st);
        var now = calendarNow();
        st.shownYear = parts.year || now.getUTCFullYear();
        st.shownMonth = parts.month || now.getUTCMonth() + 1;
        st.openSnapshot = st.hidden.value;
        panel = document.createElement("div");
        panel.className = "omp-datetime-panel";
        panelInput = st.input;
        panelToggle = st.toggle;
        st.toggle.classList.add("omp-datetime__toggle--open");
        st.toggle.setAttribute("aria-label", texts.close);
        st.wrapper.appendChild(panel);
        keepInViewport(panel);
        panelSizeWatch = watchSize(panel);
        renderPanel(st);
    }

    function enhance(input) {
        if (input._ompDatetime) { return; }
        var mode = (input.getAttribute("data-omp-datetime") || "datetime").toLowerCase();
        var template = templates[mode] || templates.datetime;

        var hidden = document.createElement("input");
        hidden.type = "hidden";
        hidden.name = input.name;
        hidden.value = input.value || "";
        input.removeAttribute("name");

        var wrapper = document.createElement("span");
        wrapper.className = input.getAttribute("data-omp-datetime-no-toggle") === null
            ? "omp-datetime"
            : "omp-datetime omp-datetime--no-toggle";
        input.parentNode.insertBefore(wrapper, input);
        wrapper.appendChild(input);
        wrapper.appendChild(hidden);

        if (input.getAttribute("data-omp-datetime-utc") === "true") {
            var suffix = document.createElement("span");
            suffix.className = "omp-datetime__suffix";
            suffix.textContent = "UTC";
            suffix.setAttribute("aria-hidden", "true");
            wrapper.appendChild(suffix);
        }

        // Quick clear between the UTC suffix and the calendar icon; hidden
        // while the field is empty or disabled.
        var clearBtn = document.createElement("button");
        clearBtn.type = "button";
        clearBtn.className = "omp-datetime__clear";
        clearBtn.setAttribute("aria-label", texts.clear);
        wrapper.appendChild(clearBtn);

        // The range popup embeds fields next to a shared calendar; those
        // fields keep the mask and quick-clear but skip their own calendar
        // toggle - one calendar, not three.
        var wantsToggle = input.getAttribute("data-omp-datetime-no-toggle") === null;
        var toggle = null;
        if (wantsToggle) {
            toggle = document.createElement("button");
            toggle.type = "button";
            toggle.className = "omp-datetime__toggle";
            toggle.setAttribute("aria-label", texts.open);
            wrapper.appendChild(toggle);
        }

        var st = {
            input: input, hidden: hidden, wrapper: wrapper, toggle: toggle, clear: clearBtn,
            mode: mode, declaredMode: mode, template: template,
            digits: [], cursor: 0, shownYear: 0, shownMonth: 1, openSnapshot: ""
        };
        // Datetime fields start date-only (time off, internally midnight);
        // a stored value with an actual time keeps the time visible so the
        // field never hides part of what it holds.
        if (mode === "datetime" && !(hidden.value.indexOf("T") >= 0 && !/T00:00$/.test(hidden.value))) {
            st.mode = "date";
            st.template = templates.date;
        }
        input._ompDatetime = st;
        input.type = "text";
        input.autocomplete = "off";
        input.spellcheck = false;
        input.classList.add("omp-datetime__input");
        digitsFromCanonical(st, hidden.value);
        render(st);

        input.addEventListener("keydown", onKeydown);
        input.addEventListener("focus", function () { st.cursor = 0; highlight(st); });
        input.addEventListener("blur", function () { window.setTimeout(function () { onBlurCommit(st); }, 0); });
        input.addEventListener("mouseup", function (event) {
            // A click anywhere in a part selects that whole segment.
            event.preventDefault();
            var position = input.selectionStart || 0;
            var best = 0;
            st.template.slots.forEach(function (slotPosition, index) {
                if (slotPosition <= position) { best = index; }
            });
            st.cursor = segmentAt(st, best)[0];
            highlight(st);
        });
        // The lock/cancel flow restores display strings; re-parse them into
        // the canonical hidden value.
        input.addEventListener("omp-datetime-restore", function () {
            var digits = input.value.replace(/[^0-9]/g, "");
            // A restored display string carries its own shape: 8 digits is a
            // date-only value, 12 is a full datetime.
            if (st.declaredMode === "datetime") {
                var wantTime = digits.length > 8;
                st.mode = wantTime ? "datetime" : "date";
                st.template = wantTime ? templates.datetime : templates.date;
                st.cursor = Math.min(st.cursor, st.template.slots.length - 1);
            }
            var complete = digits.length === st.template.slots.length;
            st.digits = st.template.slots.map(function (_, index) { return complete ? digits[index] : ""; });
            st.hidden.value = complete ? (canonicalFromDigits(st) || "") : "";
            render(st);
        });

        clearBtn.addEventListener("click", function () {
            if (input.disabled) { return; }
            st.digits = st.template.slots.map(function () { return ""; });
            st.cursor = 0;
            if (st.hidden.value !== "") {
                st.hidden.value = "";
                st.hidden.dispatchEvent(new Event("change", { bubbles: true }));
            }
            render(st);
            if (panelInput === input && panel) { renderPanel(st); }
            input.focus();
        });

        if (toggle) {
            toggle.addEventListener("click", function () {
                if (input.disabled) { return; }
                if (panelInput === input) { closePanel(); } else { openPanel(st); }
            });
        }
    }

    // --- range mode ---------------------------------------------------------
    // One field showing a whole period; the popup pairs a preset rail with
    // Från/Till date fields (full omp-datetime fields, calendars included).
    // Pages write:
    //   <span data-omp-daterange data-range-name="range" data-from-name="from"
    //         data-to-name="to" data-from-text="..." data-to-text="..."
    //         data-apply-text="...">
    //       <input type="hidden" name="range|from|to" value="..."> (all three)
    //       <span data-omp-daterange-preset="7d">Last 7 days</span> ...
    //   </span>
    // The hidden inputs are page-owned (server-rendered values, page resx
    // labels on the presets), so the page's GET contract and localization
    // stay where they were; a page that writes them itself (a lock/cancel
    // flow restoring what it stashed) dispatches omp-daterange-restore on
    // the container: the field's label and look follow the values, an open
    // popup closes, and no change event fires (the page wrote the values),
    // as with omp-datetime-restore on a single field. Nothing applies until
    // Confirm: a quick pick in
    // the rail on the left (the page's presets and a built-in Today) sets
    // the fields as a draft, and so do the dates typed, picked in the
    // calendar or nudged a day with the arrows inside each field, and Reset
    // (which empties the fields and shows the current month). Confirm
    // applies the draft (a quick
    // pick as its rolling key, anything else as a custom period; both
    // fields empty as the neutral preset) and closes; Cancel closes with
    // nothing applied, and so does Escape. A click outside with an unsaved
    // draft asks first ("You have unsaved changes."): Save (Enter), Don't
    // save, or Continue editing (Escape or Space), which keeps the popup open with
    // the draft; through the shared confirm dialog when omp-forms.js is on
    // the page (the browser's own confirm knows only save or don't save). Enter in a date field, on
    // the trigger field or with nothing in particular focused is Confirm;
    // the popup's buttons keep Enter for themselves. A click on a date
    // field arms it (a warm outline): the next calendar click sets that
    // field alone and disarms; a quick pick, Reset, arming the other field
    // or the time column's Done button disarms it too, and a click within
    // the armed field just moves the caret; otherwise the calendar's
    // two-click logic (first click starts, second ends) stands.
    // data-apply-text and
    // data-cancel-text name the two buttons (Apply/Cancel by default).
    // data-to-today="true" adds an opt-in Today button beside the To field.
    // It changes only the to-date draft (respecting data-min/data-max), never
    // the from-date; Confirm applies it like any other field edit.
    // data-precision="minute" gives the two fields a time as well (the
    // datetime mask, values yyyy-mm-ddThh:mm): quick picks and calendar
    // clicks set whole days, 00:00 to 23:59, and the time is typed or, while
    // a field is armed, clicked in the hour and minute grid in a column
    // beside the calendar, as tall as it, that folds out at the right when
    // a field is clicked and folds away again when none is armed (the popup
    // is placed with room for it from the start, so it does not move when
    // the column opens). The
    // container takes omp-daterange--active whenever the period is a known
    // preset other than the neutral one (data-neutral="all", else the first
    // preset) or a custom period, and omp-daterange--open while its popup is
    // up, so a host stylesheet can dress it like a choice picker.

    var rangePanel = null;
    var rangeContainer = null;
    var rangeSerial = 0;
    var rangePanelSizeWatch = null;

    function closeRangePanel() {
        if (rangePanel) {
            // A child calendar panel lives inside the range popup; drop it
            // with the popup or the module would point at a detached panel.
            if (panel && rangePanel.contains(panel)) { closePanel(); }
            if (rangePanelSizeWatch) { rangePanelSizeWatch.disconnect(); rangePanelSizeWatch = null; }
            var hadFocus = rangePanel.contains(document.activeElement);
            rangePanel.remove();
            rangePanel = null;
            if (rangeContainer) {
                rangeContainer.classList.remove("omp-daterange--open");
                // Focus that was in the popup (a keyboard user, or the
                // dialog's close handing it back to a control now gone)
                // goes to the field rather than falling to body. A click
                // elsewhere keeps its own focus.
                var fieldButton = rangeContainer.querySelector(".omp-daterange__field");
                if (fieldButton && hadFocus) {
                    fieldButton.focus({ preventScroll: true });
                }
            }
            rangeContainer = null;
        }
    }

    function enhanceRange(container) {
        if (container._ompDaterange) { return; }

        var names = {
            range: container.getAttribute("data-range-name") || "range",
            from: container.getAttribute("data-from-name") || "from",
            to: container.getAttribute("data-to-name") || "to"
        };
        var hiddenOf = function (name) {
            return container.querySelector('input[type="hidden"][name="' + name + '"]');
        };
        var hiddens = { range: hiddenOf(names.range), from: hiddenOf(names.from), to: hiddenOf(names.to) };
        if (!hiddens.range || !hiddens.from || !hiddens.to) { return; }

        // Each preset may carry its resolved dates (data-from/data-to,
        // computed by the page) so picking one also SETS the date fields and
        // the calendar - the preset doubles as a base to adjust from.
        var presets = Array.prototype.map.call(
            container.querySelectorAll("[data-omp-daterange-preset]"),
            function (el) {
                el.hidden = true;
                return {
                    key: el.getAttribute("data-omp-daterange-preset"),
                    label: el.textContent,
                    from: el.getAttribute("data-from") || "",
                    to: el.getAttribute("data-to") || ""
                };
            });

        // data-min and data-max bound the pickable range. Each takes "today"
        // (the current UTC day), a day count from today ("today+30",
        // "today-7") or a date (yyyy-mm-dd). Days, months and years outside
        // the bounds are disabled in the calendar, the arrows stop at them
        // and typed values clamp on apply. A cap already passed counts as
        // today, so the calendar, Today and the arrows always have somewhere
        // to go, and a floor above the cap folds to the cap. Both are
        // opt-in - without them the picker points anywhere.
        function todayIsoInZone() {
            var now = calendarNow();
            return now.getUTCFullYear() + "-" + pad(now.getUTCMonth() + 1) + "-" + pad(now.getUTCDate());
        }
        function parseLimit(raw) {
            raw = (raw || "").trim();
            var today = todayIsoInZone();
            if (raw === "today") { return today; }
            var relative = /^today([+-])(\d{1,4})$/.exec(raw);
            if (relative) {
                var date = new Date(today + "T00:00:00Z");
                date.setUTCDate(date.getUTCDate() + (relative[1] === "-" ? -1 : 1) * (+relative[2]));
                return date.toISOString().slice(0, 10);
            }
            return /^\d{4}-\d{2}-\d{2}$/.test(raw) ? raw : null;
        }
        function maxIso() {
            var cap = parseLimit(container.getAttribute("data-max"));
            var today = todayIsoInZone();
            return cap && cap < today ? today : cap;
        }
        function minIso() {
            var floor = parseLimit(container.getAttribute("data-min"));
            var cap = maxIso();
            return floor && cap && floor > cap ? cap : floor;
        }

        function currentLabel() {
            var match = presets.filter(function (preset) { return preset.key === hiddens.range.value; })[0];
            if (match) { return match.label; }
            var from = hiddens.from.value;
            var to = hiddens.to.value;
            // A single day (Today, or the same day picked twice) is one date;
            // with minute precision a whole day (00:00 to 23:59) is too, and
            // a window inside one day names the day once.
            if (from && to && dayOf(from) === dayOf(to)) {
                if (from === to || (timeOf(from) === "00:00" && timeOf(to) === "23:59")) { return dayOf(from); }
                if (minutePrecision) { return dayOf(from) + " " + timeOf(from) + " – " + timeOf(to); }
            }
            from = from.replace("T", " ");
            to = to.replace("T", " ");
            // An open start or end keeps the dash on the open side only.
            if (from && to) { return from + " – " + to; }
            if (from) { return from + " –"; }
            if (to) { return "– " + to; }
            return presets.length > 0 ? presets[0].label : "";
        }

        var field = document.createElement("button");
        field.type = "button";
        // Pages hand the button their host input class (e.g. ip-field-input)
        // so it dresses like the neighboring form fields.
        field.className = ("omp-daterange__field " + (container.getAttribute("data-field-class") || "")).trim();
        field.textContent = currentLabel();
        container.appendChild(field);
        container.classList.add("omp-daterange");
        // With minute precision the fields carry a time and the popup gets
        // wider fields; days from quick picks and the calendar span the
        // whole day, and a field keeps its typed time when its day moves.
        var minutePrecision = container.getAttribute("data-precision") === "minute";
        container.classList.toggle("omp-daterange--minute", minutePrecision);
        function dayOf(value) { return (value || "").slice(0, 10); }
        function timeOf(value) { return /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}$/.test(value || "") ? value.slice(11, 16) : ""; }
        // The value a field takes for a day: the day itself, or with minute
        // precision the day plus the field's own time, else the default
        // (00:00 for a start, 23:59 for an end).
        function dayValue(day, current, defaultTime) {
            if (!day) { return ""; }
            return minutePrecision ? day + "T" + (timeOf(current) || defaultTime) : day;
        }

        var st = { container: container, hiddens: hiddens, presets: presets, field: field };
        container._ompDaterange = st;
        // For a page that clears its filters in place: the neutral preset (or
        // any preset by key) applied as if picked, change events included.
        st.applyPreset = function (key) {
            var neutral = container.getAttribute("data-neutral") || (presets.length > 0 ? presets[0].key : "");
            var wanted = key || neutral;
            // A key the page never rendered is a mistake in the caller, not a
            // period: nothing happens, rather than the filter quietly going.
            if (!presets.some(function (preset) { return preset.key === wanted; })) { return; }
            applyChoice(wanted, "", "", false);
        };

        // The field takes the active look (the same as a choice picker with a
        // choice on) whenever the period is anything but the neutral preset:
        // the one named in data-neutral, or else the first. A custom period is
        // always a choice.
        function syncActive() {
            var neutral = container.getAttribute("data-neutral") || (presets.length > 0 ? presets[0].key : "");
            var known = presets.filter(function (preset) { return preset.key === hiddens.range.value; })[0];
            // A custom period carries the key "custom" (or none) with its dates;
            // an unknown key without dates (a stale bookmark) shows the neutral
            // label, so it is not a choice either.
            var active = known ? known.key !== neutral : !!(hiddens.from.value || hiddens.to.value);
            container.classList.toggle("omp-daterange--active", active);
        }
        syncActive();

        function applyChoice(rangeValue, fromValue, toValue, keepOpen) {
            var changed = hiddens.range.value !== rangeValue
                || hiddens.from.value !== fromValue
                || hiddens.to.value !== toValue;
            hiddens.range.value = rangeValue;
            hiddens.from.value = fromValue;
            hiddens.to.value = toValue;
            field.textContent = currentLabel();
            syncActive();
            if (!keepOpen) { closeRangePanel(); }
            if (changed) {
                hiddens.range.dispatchEvent(new Event("change", { bubbles: true }));
                container.dispatchEvent(new CustomEvent("omp-daterange-change", { bubbles: true }));
            }
        }

        // A page's lock/cancel flow restores the hidden values it stashed;
        // the field's label and look follow them again. A popup still open
        // would show its old draft and could apply it over the restored
        // values, so it closes first. No change event: the page wrote the
        // values itself, as with omp-datetime-restore on a single field.
        container.addEventListener("omp-daterange-restore", function () {
            if (rangeContainer === container) { closeRangePanel(); }
            field.textContent = currentLabel();
            syncActive();
        });

        function openRangePanel() {
            closeRangePanel();
            closePanel();
            rangePanel = document.createElement("div");
            rangePanel.className = "omp-datetime-panel omp-daterange-panel";
            rangeContainer = container;
            container.classList.add("omp-daterange--open");

            // The rail is a named group so the heading is the group's name
            // for assistive tech, not loose text before a run of buttons.
            // The draft: what Confirm would apply. A quick pick leaves its
            // key here (applied as a rolling period); any edit of the fields
            // clears it (applied as the custom dates). isDirty() says
            // whether closing would lose something.
            var draftKey = null;
            var prompting = false;
            // The armed field: clicked by the user, it takes the next
            // calendar click alone (a warm outline says so). Null means the
            // calendar's own two-click logic.
            var armedInput = null;
            function arm(input) {
                if (input !== armedInput) { gridFocus = null; }
                armedInput = input;
                [fromInput, toInput].forEach(function (other) {
                    if (!other) { return; }
                    var wrapper = other.closest(".omp-datetime") || other;
                    wrapper.classList.toggle("omp-datetime--armed", other === input);
                });
                if (input) {
                    cal.pendingStart = null;
                    cal.hoverIso = null;
                    renderRangeCalendar();
                }
                renderRangeTime();
            }
            function disarm() { if (armedInput) { arm(null); } }
            // What the fields held when the popup opened (set once the
            // rows exist); a draft is unsaved when Confirm would change
            // something: another quick pick than the applied one, or
            // fields that differ from what they opened with.
            var baseline = "";
            function fieldsSnapshot() {
                return state(fromInput).hidden.value + "|" + state(toInput).hidden.value;
            }
            function isDirty() {
                if (draftKey) { return draftKey !== hiddens.range.value; }
                return fieldsSnapshot() !== baseline;
            }

            var rail = document.createElement("div");
            rail.className = "omp-daterange-panel__presets";
            rail.setAttribute("role", "group");
            var railHeading = document.createElement("div");
            railHeading.className = "omp-daterange-panel__heading";
            railHeading.id = "omp-daterange-heading-" + (++rangeSerial);
            railHeading.textContent = texts.presets;
            rail.setAttribute("aria-labelledby", railHeading.id);
            rail.appendChild(railHeading);
            // Time order: Today first, then the page's periods, and the
            // neutral preset ("All dates") last, set off by a line.
            var neutralKey = container.getAttribute("data-neutral") || (presets.length > 0 ? presets[0].key : "");
            var orderedPresets = presets.filter(function (preset) { return preset.key !== neutralKey; })
                .concat(presets.filter(function (preset) { return preset.key === neutralKey; }));
            var addPreset = function (preset) {
                var button = document.createElement("button");
                button.type = "button";
                button.className = "omp-daterange-panel__preset";
                if (preset.key === hiddens.range.value) { button.classList.add("omp-daterange-panel__preset--active"); }
                button.textContent = preset.label;
                if (preset.key === neutralKey) { button.classList.add("omp-daterange-panel__preset--neutral"); }
                // A preset is a draft: its resolved dates go into the fields
                // and calendar (a base to nudge from), its key is what
                // Confirm applies, and the rail lights it meanwhile. The
                // neutral preset ("All dates") is no period at all, so it
                // empties both fields whatever dates its markup carries.
                button._ompPresetKey = preset.key;
                button.addEventListener("click", function () {
                    var isNeutral = preset.key === neutralKey;
                    setFieldDate(fromInput, isNeutral ? "" : dayValue(preset.from, "", "00:00"));
                    setFieldDate(toInput, isNeutral ? "" : dayValue(preset.to, "", "23:59"));
                    cal.pendingStart = null;
                    cal.hoverIso = null;
                    var anchor = isNeutral ? todayIsoNow() : (preset.to || preset.from);
                    if (/^\d{4}-\d{2}/.test(anchor)) {
                        cal.year = +anchor.slice(0, 4);
                        cal.month = +anchor.slice(5, 7);
                    }
                    Array.prototype.forEach.call(rail.children, function (other) {
                        other.classList.toggle("omp-daterange-panel__preset--active", other === button);
                    });
                    renderRangeCalendar();
                    disarm();
                    draftKey = preset.key;
                });
                rail.appendChild(button);
            };
            // Today is a quick pick of its own: the current day as the period,
            // a draft like a preset; lit while that is the period or the draft.
            var todayIsoNow = function () { return calendarNow().toISOString().slice(0, 10); };
            var todayButton = document.createElement("button");
            todayButton.type = "button";
            todayButton.className = "omp-daterange-panel__preset omp-daterange-panel__preset--today";
            todayButton.textContent = texts.today;
            todayButton._ompIsOn = function () {
                var iso = todayIsoNow();
                return hiddens.range.value === "custom" && hiddens.from.value === dayValue(iso, "", "00:00") && hiddens.to.value === dayValue(iso, "", "23:59");
            };
            todayButton.classList.toggle("omp-daterange-panel__preset--active", todayButton._ompIsOn());
            todayButton.addEventListener("click", function () {
                var current = calendarNow();
                var todayIso = todayIsoNow();
                cal.year = current.getUTCFullYear();
                cal.month = current.getUTCMonth() + 1;
                cal.pendingStart = null;
                cal.hoverIso = null;
                setFieldDate(fromInput, dayValue(todayIso, "", "00:00"));
                setFieldDate(toInput, dayValue(todayIso, "", "23:59"));
                renderRangeCalendar();
                Array.prototype.forEach.call(rail.children, function (other) {
                    other.classList.toggle("omp-daterange-panel__preset--active", other === todayButton);
                });
                disarm();
                draftKey = null;
            });
            rail.appendChild(todayButton);
            orderedPresets.forEach(addPreset);
            rangePanel.appendChild(rail);

            var fields = document.createElement("div");
            fields.className = "omp-daterange-panel__fields";
            var rows = document.createElement("div");
            rows.className = "omp-daterange-panel__rows";
            fields.appendChild(rows);
            var makeRow = function (labelText, value, defaultTime) {
                // A div with a label for the input, not a label around it:
                // the arrows beside the field must not join the field's name.
                var row = document.createElement("div");
                row.className = "omp-daterange-panel__row";
                var caption = document.createElement("label");
                caption.textContent = labelText;
                row.appendChild(caption);
                var input = document.createElement("input");
                input.id = "omp-daterange-field-" + (++rangeSerial);
                input._ompRowLabel = labelText;
                caption.htmlFor = input.id;
                input.setAttribute("data-omp-datetime", minutePrecision ? "datetime" : "date");
                // The shared range calendar below serves both fields; the
                // fields keep the mask and quick-clear only. They dress in
                // the host's input class (same one the trigger field wears)
                // so they match the page's other fields.
                input.className = container.getAttribute("data-field-class") || "";
                input.setAttribute("data-omp-datetime-no-toggle", "");
                input.value = value;
                row.appendChild(input);
                rows.appendChild(row);
                enhance(input);
                // A datetime field starts date-only until its own panel's
                // Time chip turns the time on; these fields have no panel,
                // so with minute precision the time is simply always shown.
                if (minutePrecision) {
                    setTimeVisible(state(input), true);
                    state(input).defaultTime = defaultTime;
                    render(state(input));
                }
                // A click on the field arms it for the next calendar click; a
                // click within the armed field (the time part, say) keeps it.
                input.addEventListener("click", function () { if (armedInput !== input) { arm(input); } });
                // Arrows at the right end of the field step the date a day
                // at a time (an empty field starts from today), never past
                // the cap; the calendar follows. Like typing, this waits for
                // Confirm.
                var wrapper = input.closest(".omp-datetime") || row;
                var nudge = document.createElement("span");
                nudge.className = "omp-daterange-panel__nudge";
                [[1, "▴", texts.dayForward], [-1, "▾", texts.dayBack]].forEach(function (step) {
                    var arrow = document.createElement("button");
                    arrow.type = "button";
                    arrow.className = "omp-daterange-panel__nudge-button";
                    arrow.textContent = step[1];
                    // Named with the field it moves, since there are two of each.
                    arrow.title = step[2] + " (" + labelText + ")";
                    arrow.setAttribute("aria-label", step[2] + " (" + labelText + ")");
                    arrow.addEventListener("click", function () {
                        var current = state(input).hidden.value;
                        var base = /^\d{4}-\d{2}-\d{2}/.test(current) ? dayOf(current) : calendarNow().toISOString().slice(0, 10);
                        var date = new Date(base + "T00:00:00Z");
                        date.setUTCDate(date.getUTCDate() + step[0]);
                        var iso = date.toISOString().slice(0, 10);
                        var cap = maxIso();
                        var floor = minIso();
                        if (cap && iso > cap) { iso = cap; }
                        if (floor && iso < floor) { iso = floor; }
                        setFieldDate(input, dayValue(iso, current, input === fromInput ? "00:00" : "23:59"));
                        cal.pendingStart = null;
                        cal.hoverIso = null;
                        cal.year = +iso.slice(0, 4);
                        cal.month = +iso.slice(5, 7);
                        renderRangeCalendar();
                        edited();
                    });
                    nudge.appendChild(arrow);
                });
                wrapper.appendChild(nudge);
                return input;
            };
            // With a preset active the fields open pre-set to its resolved
            // dates (the hidden inputs stay empty - the preset stays a
            // rolling period until the user applies an adjustment). The
            // neutral preset is no period, so it seeds nothing whatever
            // dates its markup carries, as its click does.
            var activePreset = presets.filter(function (preset) { return preset.key === hiddens.range.value && preset.key !== neutralKey; })[0] || null;
            var seedFrom = hiddens.from.value || (activePreset ? activePreset.from : "");
            var seedTo = hiddens.to.value || (activePreset ? activePreset.to : "");
            // A day without a time (a date-only page value) seeds the whole
            // day with minute precision: 00:00 for the start, 23:59 for the end.
            var fromInput = makeRow(container.getAttribute("data-from-text") || names.from, dayValue(dayOf(seedFrom), seedFrom, "00:00"), "00:00");
            var toInput = makeRow(container.getAttribute("data-to-text") || names.to, dayValue(dayOf(seedTo), seedTo, "23:59"), "23:59");

            // An opted-in host gets a separate To-only Today action. Like a
            // typed edit or a nudge it changes the draft, not the host values;
            // Confirm keeps the existing cap and reversed-range behaviour.
            if (container.getAttribute("data-to-today") === "true") {
                var toTodayButton = document.createElement("button");
                toTodayButton.type = "button";
                toTodayButton.className = "omp-datetime-panel__action omp-daterange-panel__to-today";
                toTodayButton.textContent = texts.toToday;
                toTodayButton.setAttribute("aria-label", texts.toTodayAria);
                toTodayButton.addEventListener("click", function () {
                    var iso = todayIsoNow();
                    var cap = maxIso();
                    var floor = minIso();
                    if (cap && iso > cap) { iso = cap; }
                    if (floor && iso < floor) { iso = floor; }
                    setFieldDate(toInput, dayValue(iso, state(toInput).hidden.value, "23:59"));
                    cal.pendingStart = null;
                    cal.hoverIso = null;
                    cal.year = +iso.slice(0, 4);
                    cal.month = +iso.slice(5, 7);
                    renderRangeCalendar();
                    disarm();
                    edited();
                });
                var toField = toInput.closest(".omp-datetime");
                var toRow = toInput.closest(".omp-daterange-panel__row");
                var toFieldWithToday = document.createElement("div");
                toFieldWithToday.className = "omp-daterange-panel__to-field";
                toRow.insertBefore(toFieldWithToday, toField);
                toFieldWithToday.appendChild(toField);
                toFieldWithToday.appendChild(toTodayButton);
            }

            // --- shared range calendar: click start, click end ------------
            var calHost = document.createElement("div");
            calHost.className = "omp-datetime-panel__calendar";
            fields.appendChild(calHost);
            // With minute precision, the hour and minute grid of the single
            // field's popup shows under the calendar while a field is armed
            // and sets that field's time; a day click still sets its day.
            // With minute precision a column at the right of the fields
            // holds the hour and minute grid for the armed field, as tall
            // as the calendar. It is folded (no width) while no field is
            // armed and folds out when one is; the popup is placed with
            // that room counted in (see _ompGrowth).
            var timeHost = document.createElement("div");
            timeHost.className = "omp-daterange-panel__time-host omp-daterange-panel__time-host--collapsed";
            // The column's full room: its 14px gap, then its border box (the
            // 14px of padding, the 1px line and the 206px grid), as in the CSS.
            var timeColumnWidth = 14 + 14 + 1 + 206;
            // A cell click re-renders the grid (through the field's change),
            // which would drop keyboard focus to body; the clicked cell is
            // remembered and focused again in the new grid.
            var gridFocus = null;
            function renderRangeTime() {
                timeHost.textContent = "";
                if (!minutePrecision) { return; }
                if (!armedInput) {
                    gridFocus = null;
                    timeHost.classList.add("omp-daterange-panel__time-host--collapsed");
                    return;
                }
                timeHost.classList.remove("omp-daterange-panel__time-host--collapsed");
                var st = state(armedInput);
                var parts = selectedParts(st);
                var time = document.createElement("div");
                time.className = "omp-datetime-panel__time";
                var timeTitle = document.createElement("div");
                timeTitle.className = "omp-datetime-panel__time-title omp-daterange-panel__time-title";
                var titleText = document.createElement("span");
                titleText.textContent = texts.time + " · " + (armedInput._ompRowLabel || "");
                timeTitle.appendChild(titleText);
                // Done leaves the armed mode without changing anything: the
                // way out after a click in the wrong field.
                var done = document.createElement("button");
                done.type = "button";
                done.className = "omp-daterange-panel__time-done";
                done.textContent = texts.timeDone;
                // Focus goes back to the field it was for: the button itself
                // is gone with the grid once the field is disarmed (a focus,
                // unlike a click, does not arm the field again).
                done.addEventListener("click", function () {
                    var field = armedInput;
                    disarm();
                    if (field) { field.focus({ preventScroll: true }); }
                });
                timeTitle.appendChild(done);
                time.appendChild(timeTitle);
                var hours = document.createElement("div");
                hours.className = "omp-datetime-panel__hours";
                for (var hour = 0; hour < 24; hour++) {
                    (function (value) {
                        var button = document.createElement("button");
                        button.type = "button";
                        button.className = "omp-datetime-panel__cell";
                        button.textContent = pad(value);
                        if (parts.hour === value) { button.classList.add("omp-datetime-panel__cell--selected"); }
                        button.addEventListener("click", function () { gridFocus = { kind: "hour", value: value }; setTimePart(st, value, parts.minute === null ? 0 : null); });
                        if (gridFocus && gridFocus.kind === "hour" && gridFocus.value === value) { button.setAttribute("data-grid-focus", ""); }
                        hours.appendChild(button);
                    })(hour);
                }
                time.appendChild(hours);
                var minutes = document.createElement("div");
                minutes.className = "omp-datetime-panel__minutes";
                var minuteValues = [];
                for (var m = 0; m < 60; m += 5) { minuteValues.push(m); }
                if (parts.minute !== null && minuteValues.indexOf(parts.minute) < 0) {
                    minuteValues.push(parts.minute);
                    minuteValues.sort(function (a, b) { return a - b; });
                }
                minuteValues.forEach(function (value) {
                    var button = document.createElement("button");
                    button.type = "button";
                    button.className = "omp-datetime-panel__cell";
                    button.textContent = ":" + pad(value);
                    if (parts.minute === value) { button.classList.add("omp-datetime-panel__cell--selected"); }
                    button.addEventListener("click", function () { gridFocus = { kind: "minute", value: value }; setTimePart(st, parts.hour === null ? 0 : null, value); });
                    if (gridFocus && gridFocus.kind === "minute" && gridFocus.value === value) { button.setAttribute("data-grid-focus", ""); }
                    minutes.appendChild(button);
                });
                // The block's share of the column's height is its row count
                // (six cells to a row), so its cells come out as tall as the
                // hours' whatever the number of cells.
                minutes.style.flexGrow = String(Math.ceil(minuteValues.length / 6));
                time.appendChild(minutes);
                timeHost.appendChild(time);
                var refocus = timeHost.querySelector("[data-grid-focus]");
                if (refocus && (document.activeElement === document.body || !document.activeElement || !document.activeElement.isConnected)) {
                    refocus.focus({ preventScroll: true });
                }
            }

            var initialIso = seedFrom || seedTo;
            var initial = /^\d{4}-\d{2}-\d{2}/.test(initialIso || "")
                ? { year: +initialIso.slice(0, 4), month: +initialIso.slice(5, 7) }
                : { year: calendarNow().getUTCFullYear(), month: calendarNow().getUTCMonth() + 1 };
            var cal = { year: initial.year, month: initial.month, pendingStart: null, hoverIso: null };

            function isoOfCell(cellDate) {
                return cellDate.getUTCFullYear() + "-" + pad(cellDate.getUTCMonth() + 1) + "-" + pad(cellDate.getUTCDate());
            }

            function setFieldDate(input, iso) {
                var fieldState = state(input);
                digitsFromCanonical(fieldState, iso);
                fieldState.hidden.value = iso;
                fieldState.cursor = 0;
                render(fieldState);
            }

            function onDayPicked(iso) {
                if (armedInput) {
                    setFieldDate(armedInput, dayValue(iso, state(armedInput).hidden.value, armedInput === fromInput ? "00:00" : "23:59"));
                    cal.pendingStart = null;
                    cal.hoverIso = null;
                    arm(null);
                    renderRangeCalendar();
                    return;
                }
                if (cal.pendingStart === null) {
                    cal.pendingStart = iso;
                    cal.hoverIso = null;
                    setFieldDate(fromInput, dayValue(iso, state(fromInput).hidden.value, "00:00"));
                    setFieldDate(toInput, "");
                } else {
                    var start = cal.pendingStart;
                    var end = iso;
                    if (end < start) { var swap = start; start = end; end = swap; }
                    setFieldDate(fromInput, dayValue(start, state(fromInput).hidden.value, "00:00"));
                    setFieldDate(toInput, dayValue(end, "", "23:59"));
                    cal.pendingStart = null;
                    cal.hoverIso = null;
                }
                renderRangeCalendar();
            }

            function renderRangeCalendar() {
                calHost.textContent = "";
                var from = dayOf(state(fromInput).hidden.value);
                var to = dayOf(state(toInput).hidden.value);
                // While the second click is pending, the preview range runs
                // from the first click to the hovered day. Otherwise it is
                // the span between the two fields whichever holds the
                // earlier date: an armed pick may put Till before Från, and
                // Confirm swaps them later.
                var previewFrom = from;
                var previewTo = to;
                if (from && to && to < from) { previewFrom = to; previewTo = from; }
                if (cal.pendingStart !== null && cal.hoverIso !== null) {
                    previewFrom = cal.pendingStart < cal.hoverIso ? cal.pendingStart : cal.hoverIso;
                    previewTo = cal.pendingStart < cal.hoverIso ? cal.hoverIso : cal.pendingStart;
                }
                var now = calendarNow();
                var max = maxIso();
                var maxYear = max ? +max.slice(0, 4) : 0;
                var maxMonth = max ? +max.slice(5, 7) : 0;
                var min = minIso();
                var minYear = min ? +min.slice(0, 4) : 0;
                var minMonth = min ? +min.slice(5, 7) : 0;

                var head = document.createElement("div");
                head.className = "omp-datetime-panel__head";
                var prev = document.createElement("button");
                prev.type = "button"; prev.className = "omp-datetime-panel__step"; prev.textContent = "‹";
                prev.disabled = !!min && cal.year === minYear && cal.month === minMonth;
                prev.addEventListener("click", function () {
                    cal.month -= 1;
                    if (cal.month < 1) { cal.month = 12; cal.year -= 1; }
                    renderRangeCalendar();
                });
                var monthSelect = document.createElement("select");
                monthSelect.className = "omp-datetime-panel__select";
                monthNames().forEach(function (name, index) {
                    var option = document.createElement("option");
                    option.value = String(index + 1); option.textContent = name; option.selected = index + 1 === cal.month;
                    if (max && cal.year === maxYear && index + 1 > maxMonth) { option.disabled = true; }
                    if (min && cal.year === minYear && index + 1 < minMonth) { option.disabled = true; }
                    monthSelect.appendChild(option);
                });
                monthSelect.addEventListener("change", function () { cal.month = +monthSelect.value; renderRangeCalendar(); });
                var yearSelect = document.createElement("select");
                yearSelect.className = "omp-datetime-panel__select";
                // The year list stays the same from one pick to the next: the
                // bounds' years when they are set, otherwise ten years to
                // either side of today; the shown year is always in it.
                var todayYear = +todayIsoInZone().slice(0, 4);
                var firstYear = min ? minYear : todayYear - 10;
                var lastYear = max ? maxYear : todayYear + 10;
                if (cal.year < firstYear) { firstYear = cal.year; }
                if (cal.year > lastYear) { lastYear = cal.year; }
                for (var y = firstYear; y <= lastYear; y++) {
                    var yearOption = document.createElement("option");
                    yearOption.value = String(y); yearOption.textContent = String(y); yearOption.selected = y === cal.year;
                    yearSelect.appendChild(yearOption);
                }
                yearSelect.addEventListener("change", function () {
                    cal.year = +yearSelect.value;
                    if (max && cal.year === maxYear && cal.month > maxMonth) { cal.month = maxMonth; }
                    if (min && cal.year === minYear && cal.month < minMonth) { cal.month = minMonth; }
                    renderRangeCalendar();
                });
                var next = document.createElement("button");
                next.type = "button"; next.className = "omp-datetime-panel__step"; next.textContent = "›";
                next.disabled = !!max && cal.year === maxYear && cal.month === maxMonth;
                next.addEventListener("click", function () {
                    cal.month += 1;
                    if (cal.month > 12) { cal.month = 1; cal.year += 1; }
                    renderRangeCalendar();
                });
                head.append(prev, monthSelect, yearSelect, next);
                calHost.appendChild(head);

                var grid = document.createElement("div");
                grid.className = "omp-datetime-panel__grid";
                var weekHead = document.createElement("span");
                weekHead.className = "omp-datetime-panel__weekno";
                weekHead.textContent = texts.week;
                grid.appendChild(weekHead);
                weekdayNames().forEach(function (name) {
                    var label = document.createElement("span");
                    label.className = "omp-datetime-panel__weekday";
                    label.textContent = name;
                    grid.appendChild(label);
                });

                var first = new Date(Date.UTC(cal.year, cal.month - 1, 1));
                var startOffset = (first.getUTCDay() + 6) % 7;
                var cursor = new Date(Date.UTC(cal.year, cal.month - 1, 1 - startOffset));
                for (var week = 0; week < 6; week++) {
                    var weekCell = document.createElement("span");
                    weekCell.className = "omp-datetime-panel__weekno";
                    weekCell.textContent = String(isoWeek(cursor));
                    grid.appendChild(weekCell);
                    for (var dayIndex = 0; dayIndex < 7; dayIndex++) {
                        (function (cellDate) {
                            var iso = isoOfCell(cellDate);
                            var button = document.createElement("button");
                            button.type = "button";
                            button.className = "omp-datetime-panel__day";
                            button.textContent = String(cellDate.getUTCDate());
                            if (cellDate.getUTCMonth() !== cal.month - 1) { button.classList.add("omp-datetime-panel__day--outside"); }
                            if (cellDate.getUTCFullYear() === now.getUTCFullYear() && cellDate.getUTCMonth() === now.getUTCMonth() && cellDate.getUTCDate() === now.getUTCDate()) {
                                button.classList.add("omp-datetime-panel__day--today");
                            }
                            if (iso === from || iso === to || iso === cal.pendingStart) {
                                button.classList.add("omp-datetime-panel__day--selected");
                            } else if (previewFrom && previewTo && iso > previewFrom && iso < previewTo) {
                                button.classList.add("omp-datetime-panel__day--range");
                            }
                            if ((max && iso > max) || (min && iso < min)) {
                                button.disabled = true;
                                button.classList.add("omp-datetime-panel__day--disabled");
                            } else {
                                button.addEventListener("click", function () { onDayPicked(iso); });
                                if (cal.pendingStart !== null) {
                                    button.addEventListener("mouseenter", function () {
                                        if (cal.hoverIso !== iso) { cal.hoverIso = iso; renderRangeCalendar(); }
                                    });
                                }
                            }
                            grid.appendChild(button);
                        })(new Date(cursor));
                        cursor.setUTCDate(cursor.getUTCDate() + 1);
                    }
                }
                calHost.appendChild(grid);
            }

            // Typed edits move the highlights too; the hidden inputs bubble
            // a change on every committed mask edit or quick-clear.
            rows.addEventListener("change", function () {
                cal.pendingStart = null;
                cal.hoverIso = null;
                renderRangeCalendar();
                renderRangeTime();
                edited();
            });
            calHost.addEventListener("click", function (event) {
                if (event.target.closest(".omp-datetime-panel__day")) { edited(); }
            });

            renderRangeCalendar();

            var footer = document.createElement("div");
            footer.className = "omp-datetime-panel__footer";
            // The rail's highlight follows whatever the period is now; while
            // the fields hold a draft that differs from it (a nudge, a typed
            // date, a calendar pick, Clear) no quick pick is lit, since
            // Confirm would apply the draft, not the lit one.
            function dimRail() {
                Array.prototype.forEach.call(rail.children, function (button) {
                    button.classList.remove("omp-daterange-panel__preset--active");
                });
            }
            // An edit of the fields makes the draft a custom period.
            function edited() {
                dimRail();
                draftKey = null;
            }
            // Bottom-left: Reset empties both fields (each field also has
            // its own quick-clear X for one end) and brings the calendar
            // back to the current month; like every edit on this side it
            // waits for Confirm. Bottom-right: Cancel closes with nothing
            // applied, Confirm applies what the fields hold.
            var clearButton = document.createElement("button");
            clearButton.type = "button";
            clearButton.className = "omp-datetime-panel__action";
            clearButton.textContent = texts.reset;
            clearButton.addEventListener("click", function () {
                setFieldDate(fromInput, "");
                setFieldDate(toInput, "");
                cal.pendingStart = null;
                cal.hoverIso = null;
                var now = todayIsoNow();
                cal.year = +now.slice(0, 4);
                cal.month = +now.slice(5, 7);
                disarm();
                renderRangeCalendar();
                edited();
            });
            footer.appendChild(clearButton);
            var cancel = document.createElement("button");
            cancel.type = "button";
            cancel.className = "omp-datetime-panel__action omp-daterange-panel__cancel";
            cancel.textContent = container.getAttribute("data-cancel-text") || texts.cancel;
            cancel.addEventListener("click", function () { closeRangePanel(); });
            footer.appendChild(cancel);
            var apply = document.createElement("button");
            apply.type = "button";
            apply.className = "omp-datetime-panel__action omp-datetime-panel__action--on omp-daterange-panel__apply";
            apply.textContent = container.getAttribute("data-apply-text") || texts.confirm;
            function confirmDraft() {
                // A day typed without a time takes the field's default time
                // before anything is read.
                [fromInput, toInput].forEach(function (input) {
                    var st = state(input);
                    padSegments(st);
                    fillDefaultTime(st);
                    if (canonicalFromDigits(st) !== null) { commit(st); }
                });
                // Nothing to apply: the popup just closes, so an untouched
                // rolling preset is not rewritten as fixed dates.
                if (!isDirty()) { closeRangePanel(); return; }
                if (draftKey) {
                    applyChoice(draftKey, "", "", false);
                    return;
                }
                var fromValue = state(fromInput).hidden.value;
                var toValue = state(toInput).hidden.value;
                var neutral = container.getAttribute("data-neutral") || (presets.length > 0 ? presets[0].key : "");
                if (fromValue === "" && toValue === "" && neutral) {
                    applyChoice(neutral, "", "", false);
                } else {
                    // Reversed bounds are swapped and typed future dates
                    // clamp to the cap, rather than rejected - the server
                    // does the same, so the page never disagrees.
                    var cap = maxIso();
                    if (cap) {
                        if (dayOf(fromValue) > cap) { fromValue = dayValue(cap, fromValue, "00:00"); }
                        if (dayOf(toValue) > cap) { toValue = dayValue(cap, toValue, "23:59"); }
                    }
                    var floor = minIso();
                    if (floor) {
                        if (fromValue !== "" && dayOf(fromValue) < floor) { fromValue = dayValue(floor, fromValue, "00:00"); }
                        if (toValue !== "" && dayOf(toValue) < floor) { toValue = dayValue(floor, toValue, "23:59"); }
                    }
                    if (fromValue !== "" && toValue !== "" && fromValue > toValue) {
                        if (dayOf(fromValue) !== dayOf(toValue)) {
                            // Reversed days (an armed pick put Till before
                            // Från): the days change places and each end
                            // keeps its own time of day, so the start does
                            // not end up at 23:59 and the end at 00:00.
                            var fromDay = dayOf(fromValue);
                            var toDay = dayOf(toValue);
                            fromValue = dayValue(toDay, fromValue, "00:00");
                            toValue = dayValue(fromDay, toValue, "23:59");
                        } else {
                            // One day with its times reversed: the times
                            // change places.
                            var swap = fromValue; fromValue = toValue; toValue = swap;
                        }
                    }
                    applyChoice("custom", fromValue, toValue, false);
                }
            }
            apply.addEventListener("click", confirmDraft);
            // Closing with an unsaved draft asks first: Save (Enter) applies
            // it, Don't save drops it and closes, Continue editing (Escape,
            // and Space, since it starts focused) keeps the popup open. The
            // shared dialog when the page has it; the browser's own
            // otherwise, where OK saves and Cancel drops.
            function askUnsaved() {
                if (typeof window.ompConfirm === "function") {
                    return window.ompConfirm(texts.unsaved, { okLabel: texts.save, cancelLabel: texts.keepEditing, extraLabel: texts.discard, enter: "ok" });
                }
                return Promise.resolve(window.confirm(texts.unsaved) ? true : "extra");
            }
            function requestClose() {
                if (!rangePanel) { return; }
                if (!isDirty()) { closeRangePanel(); return; }
                if (prompting) { return; }
                prompting = true;
                // Asked on the next tick so the key or click that asked for
                // the close is fully over before the dialog listens. If
                // that click opened a dialog of its own (a Delete button's
                // confirmation, say) the shared dialog is taken: the popup
                // then just stays open with its draft instead of talking
                // over that question.
                new Promise(function (resolve) { setTimeout(resolve, 0); }).then(function () {
                    if (document.querySelector(".omp-confirm-dialog[open]")) { return null; }
                    return askUnsaved();
                }).then(function (answer) {
                    prompting = false;
                    if (answer === null || !rangePanel) { return; }
                    if (answer === true) { confirmDraft(); return; }
                    if (answer === "extra") { closeRangePanel(); return; }
                    // false: keep editing, the popup and its draft stay. Focus
                    // comes back into the popup if the click that asked left
                    // it elsewhere, so Enter is Confirm and not the host form.
                    if (!rangePanel.contains(document.activeElement)) { apply.focus({ preventScroll: true }); }
                }, function () {
                    prompting = false;
                });
            }
            rangePanel._ompRequestClose = requestClose;
            rangePanel._ompConfirm = confirmDraft;
            // Escape is Cancel: the popup closes with nothing applied, no
            // question asked, exactly like the footer's Cancel button.
            rangePanel._ompEscape = function () {
                closeRangePanel();
                return true;
            };
            footer.appendChild(apply);
            fields.appendChild(footer);
            if (minutePrecision) {
                fields.appendChild(timeHost);
                renderRangeTime();
                // The room the column still has to grow: its full width less
                // what it takes right now (measured, so a placement made in
                // the middle of the fold-out comes out the same as before and
                // after it); none on a narrow window, where it folds under.
                rangePanel._ompGrowth = function () {
                    if (window.matchMedia && window.matchMedia("(max-width: 900px)").matches) { return 0; }
                    var taken = timeHost.getBoundingClientRect().width + (parseFloat(window.getComputedStyle(timeHost).marginLeft) || 0);
                    return Math.max(0, timeColumnWidth - taken);
                };
            }
            rangePanel.appendChild(fields);

            container.appendChild(rangePanel);
            baseline = fieldsSnapshot();
            // The tip aims at the field's calendar glyph (its right end).
            rangePanel._ompBaseLeft = 0;
            rangePanel._ompCaretX = function () { return field.getBoundingClientRect().right - 18; };
            keepInViewport(rangePanel);
            rangePanelSizeWatch = watchSize(rangePanel);
        }

        field.addEventListener("click", function () {
            if (rangeContainer === container) { requestRangeClose(); } else { openRangePanel(); }
        });
    }

    function init(root) {
        (root || document).querySelectorAll("input[data-omp-datetime]").forEach(enhance);
        (root || document).querySelectorAll("[data-omp-daterange]").forEach(enhanceRange);
    }

    document.addEventListener("click", function (event) {
        // A click on a panel button re-renders the panel synchronously, so
        // by the time this bubbles the target is detached; a detached
        // target was inside the panel and must not close it.
        if (!event.target.isConnected) { return; }
        // A click in the unsaved-draft dialog is not a click outside, for
        // the range popup or a calendar behind it.
        if (event.target.closest && event.target.closest(".omp-confirm-dialog")) { return; }
        if (panel && !panel.contains(event.target) && !(panelInput && panelInput._ompDatetime.wrapper.contains(event.target))) {
            closePanel();
        }
        if (rangePanel && rangeContainer && !rangeContainer.contains(event.target)) {
            requestRangeClose();
        }
    });
    document.addEventListener("keydown", function (event) {
        // An open dialog (the unsaved-draft question) owns Escape itself.
        if (event.target.closest && event.target.closest("dialog[open]")) { return; }
        if (event.key === "Enter" && rangePanel && !panel && typeof rangePanel._ompConfirm === "function") {
            // Enter is Confirm from a date field (its own handler has just
            // committed the typed date), from the trigger field, or with
            // nothing in particular focused. The popup's buttons and
            // selects keep Enter for their own activation.
            var target = event.target;
            var ownsEnter = target.closest && target.closest("button, select, textarea, a[href]");
            var onField = rangeContainer && target === rangeContainer.querySelector(".omp-daterange__field");
            // A half-typed (or impossible) date stays with the user:
            // confirming would post the field's last committed value and
            // drop the digits, and the host form must not submit either.
            var halfTyped = target._ompDatetime && rangePanel.contains(target) && canonicalFromDigits(target._ompDatetime) === null;
            if (halfTyped) { event.preventDefault(); return; }
            if (onField || (!ownsEnter && (rangePanel.contains(target) || target === document.body))) {
                event.preventDefault();
                rangePanel._ompConfirm();
                return;
            }
        }
        if (event.key === "Escape") {
            // The child calendar closes first; a second Escape closes the
            // range popup itself, as Cancel does.
            if (panel) { closePanel(); } else if (rangePanel) {
                // Without this the same Escape would also cancel the
                // unsaved-draft dialog the moment it opens.
                event.preventDefault();
                if (typeof rangePanel._ompEscape === "function" && rangePanel._ompEscape()) { return; }
                requestRangeClose();
            }
        }
    });

    // The range popup decides itself whether closing needs a question.
    function requestRangeClose() {
        if (rangePanel && typeof rangePanel._ompRequestClose === "function") {
            rangePanel._ompRequestClose();
        } else {
            closeRangePanel();
        }
    }

    // applyRangePreset(container, key): a period picker takes the preset with
    // that key (the neutral one when the key is omitted), as if the user had
    // picked it; the page hears the same change events. A key the picker
    // does not offer is ignored.
    function applyRangePreset(container, key) {
        var st = container && container._ompDaterange;
        if (st && st.applyPreset) { st.applyPreset(key); }
    }

    window.ompDatetime = { init: init, applyRangePreset: applyRangePreset, calendarNow: calendarNow };

    if (document.readyState === "loading") {
        document.addEventListener("DOMContentLoaded", function () { init(document); });
    } else {
        init(document);
    }
}());
