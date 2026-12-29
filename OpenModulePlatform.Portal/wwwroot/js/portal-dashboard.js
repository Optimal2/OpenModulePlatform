// File: OpenModulePlatform.Portal/wwwroot/js/portal-dashboard.js
(() => {
    'use strict';

    // Same guard as portal-topbar.js:823 (R3-E6). Only same-origin, absolute-path
    // destinations are followed, so a row written outside the validated write path cannot
    // carry a "javascript:" or off-site URL into window.location (R8-P1-2).
    function isSafeLocalDestination(url) {
        if (typeof url !== 'string' || url.length === 0) {
            return false;
        }
        return url.charAt(0) === '/' && url.charAt(1) !== '/' && url.charAt(1) !== '\\';
    }

    // Same rule as the top bar's favorite rows: a favorite may point at an app on another
    // host, so absolute http and https addresses are valid here, but no other scheme is.
    function isSafeFavoriteHref(url) {
        if (typeof url !== 'string' || url.trim().length === 0) {
            return false;
        }
        try {
            const protocol = new URL(url, document.baseURI).protocol;
            return protocol === 'http:' || protocol === 'https:';
        } catch {
            return false;
        }
    }

    const minWidth = 160;
    const minHeight = 96;
    const defaultGridSize = 32;
    const defaultMinCanvasHeight = 640;
    const defaultBottomPadding = 64;
    const defaultViewBottomPadding = 32;
    const defaultEmptyCanvasHeight = 220;
    const dashboardDraftStoragePrefix = 'omp.dashboardDraft.';
    const dashboardDraftSchemaVersion = 1;
    const dashboardDraftTtlMs = 24 * 60 * 60 * 1000;
    const dashboardDraftWriteDelayMs = 600;
    const favoriteChangedEvent = 'omp:navigation-favorite-changed';
    const notificationChangedEvent = 'omp:notification-state-changed';
    const sessionStatusWarningEvent = 'omp:session-status-warning';
    const pushEventName = 'omp:push-event';
    const pushNotificationCategory = 'topbar.notification-state-changed';
    const pushMessageCategory = 'topbar.message-state-changed';
    const pushRefreshDebounceMs = 250;
    const musicObjectUrls = new Set();
    const blankImageObjectUrls = new Set();
    let nextBlankWidgetAdminId = 0;
    let activeWidgetPopup = null;
    let activeWidgetPopupDrag = null;
    let dashboardWidgetPopupId = 0;
    let blankWidgetImagesCache = null;
    let dashboardNotificationRefreshTimer = 0;
    let dashboardMessageRefreshTimer = 0;

    function openDashboardWidgetPopup(options) {
        const anchor = options?.anchor || null;
        const content = options?.content || null;
        const ownerWidget = options?.ownerWidget || anchor?.closest?.('[data-dashboard-widget]') || null;
        const root = anchor?.closest?.('[data-dashboard-root]') || ownerWidget?.closest?.('[data-dashboard-root]') || null;
        const canvas = root?.querySelector?.('[data-dashboard-canvas]') || null;
        const layer = canvas?.querySelector?.('[data-dashboard-widget-popup-layer]') || null;

        if (!anchor || !content || !root || !canvas || !layer || (root.classList.contains('is-editing') && options?.allowInEditMode !== true)) {
            return false;
        }

        closeDashboardWidgetPopup({ restoreFocus: false });

        const placeholder = document.createComment('dashboard-widget-popup-placeholder');
        const originalParent = content.parentNode;
        const originalNextSibling = content.nextSibling;
        const originalState = {
            hidden: content.hidden,
            position: content.style.position,
            inset: content.style.inset,
            left: content.style.left,
            top: content.style.top,
            right: content.style.right,
            bottom: content.style.bottom,
            width: content.style.width,
            maxWidth: content.style.maxWidth,
            maxHeight: content.style.maxHeight,
            visibility: content.style.visibility
        };

        if (originalParent) {
            originalParent.insertBefore(placeholder, originalNextSibling);
        }

        if (!content.id) {
            dashboardWidgetPopupId += 1;
            content.id = `omp-dashboard-widget-popup-${dashboardWidgetPopupId}`;
        }

        activeWidgetPopup = {
            anchor,
            content,
            canvas,
            layer,
            dragHandle: null,
            ownerWidget,
            ownerWidgetId: options.ownerWidgetId || ownerWidget?.dataset?.userActiveWidgetId || '',
            onClose: typeof options.onClose === 'function' ? options.onClose : null,
            originalParent,
            placeholder,
            originalState,
            placement: options.placement || 'bottom-start'
        };

        content.classList.add('omp-dashboard-widget-popup');
        content.classList.add('is-dashboard-widget-popup-draggable');
        content.hidden = false;
        content.style.position = 'absolute';
        content.style.inset = 'auto';
        content.style.left = '0px';
        content.style.top = '0px';
        content.style.right = 'auto';
        content.style.bottom = 'auto';
        content.style.visibility = 'hidden';
        layer.appendChild(content);

        const dragHandle = document.createElement('span');
        dragHandle.className = 'omp-dashboard-widget-popup__drag-handle';
        dragHandle.setAttribute('aria-hidden', 'true');
        dragHandle.addEventListener('pointerdown', handleDashboardWidgetPopupDragStart);
        content.prepend(dragHandle);
        activeWidgetPopup.dragHandle = dragHandle;

        anchor.setAttribute('aria-expanded', 'true');
        anchor.setAttribute('aria-controls', content.id);

        bindDashboardWidgetPopupEvents();
        positionDashboardWidgetPopup();
        content.style.visibility = originalState.visibility || '';
        return true;
    }

    function closeDashboardWidgetPopup(options = {}) {
        const popup = activeWidgetPopup;
        if (!popup) {
            return;
        }

        activeWidgetPopup = null;
        unbindDashboardWidgetPopupEvents();
        cancelDashboardWidgetPopupDrag();

        const { anchor, content, placeholder, originalState, onClose } = popup;
        popup.dragHandle?.remove();
        content.classList.remove('omp-dashboard-widget-popup');
        content.classList.remove('is-dashboard-widget-popup-draggable');
        content.hidden = originalState.hidden;
        content.style.position = originalState.position;
        content.style.inset = originalState.inset;
        content.style.left = originalState.left;
        content.style.top = originalState.top;
        content.style.right = originalState.right;
        content.style.bottom = originalState.bottom;
        content.style.width = originalState.width;
        content.style.maxWidth = originalState.maxWidth;
        content.style.maxHeight = originalState.maxHeight;
        content.style.visibility = originalState.visibility;

        if (placeholder?.parentNode) {
            placeholder.parentNode.insertBefore(content, placeholder);
            placeholder.remove();
        } else {
            content.remove();
        }

        if (anchor?.isConnected) {
            anchor.setAttribute('aria-expanded', 'false');
            if (options.restoreFocus) {
                anchor.focus({ preventScroll: true });
            }
        }

        onClose?.();
    }

    function isDashboardWidgetPopupOpenFor(content) {
        return !!activeWidgetPopup && activeWidgetPopup.content === content;
    }

    function closeDashboardWidgetPopupForWidget(widget) {
        if (activeWidgetPopup?.ownerWidget === widget) {
            closeDashboardWidgetPopup({ restoreFocus: false });
        }
    }

    function positionDashboardWidgetPopup() {
        const popup = activeWidgetPopup;
        if (!popup || !popup.anchor.isConnected || !popup.content.isConnected) {
            closeDashboardWidgetPopup({ restoreFocus: false });
            return;
        }

        const { anchor, content, canvas, placement } = popup;
        const gap = 8;
        const viewportPadding = 12;
        const anchorRect = anchor.getBoundingClientRect();
        const canvasRect = canvas.getBoundingClientRect();

        content.style.maxWidth = `calc(100vw - ${viewportPadding * 2}px)`;
        content.style.maxHeight = `min(70vh, ${Math.max(180, window.innerHeight - viewportPadding * 2)}px)`;

        const popupRect = content.getBoundingClientRect();
        const openUpward = anchorRect.bottom + gap + popupRect.height > window.innerHeight - viewportPadding
            && anchorRect.top - gap - popupRect.height >= viewportPadding;

        let clientTop = openUpward
            ? anchorRect.top - popupRect.height - gap
            : anchorRect.bottom + gap;
        let clientLeft = placement.endsWith('end')
            ? anchorRect.right - popupRect.width
            : anchorRect.left;

        clientLeft = Math.min(
            Math.max(clientLeft, viewportPadding),
            Math.max(viewportPadding, window.innerWidth - popupRect.width - viewportPadding));
        clientTop = Math.min(
            Math.max(clientTop, viewportPadding),
            Math.max(viewportPadding, window.innerHeight - popupRect.height - viewportPadding));

        content.style.left = `${clientLeft - canvasRect.left}px`;
        content.style.top = `${clientTop - canvasRect.top}px`;
    }

    function handleDashboardWidgetPopupDragStart(event) {
        const popup = activeWidgetPopup;
        if (!popup || event.button !== 0) {
            return;
        }

        event.preventDefault();
        event.stopPropagation();

        const contentRect = popup.content.getBoundingClientRect();
        const canvasRect = popup.canvas.getBoundingClientRect();
        activeWidgetPopupDrag = {
            pointerId: event.pointerId,
            popup,
            startClientX: event.clientX,
            startClientY: event.clientY,
            startLeft: contentRect.left - canvasRect.left,
            startTop: contentRect.top - canvasRect.top
        };

        popup.content.classList.add('is-dashboard-widget-popup-dragging');
        document.addEventListener('pointermove', handleDashboardWidgetPopupDragMove, true);
        document.addEventListener('pointerup', handleDashboardWidgetPopupDragEnd, true);
        document.addEventListener('pointercancel', handleDashboardWidgetPopupDragEnd, true);
        event.currentTarget?.setPointerCapture?.(event.pointerId);
    }

    function handleDashboardWidgetPopupDragMove(event) {
        const drag = activeWidgetPopupDrag;
        if (!drag || event.pointerId !== drag.pointerId || !drag.popup.content.isConnected) {
            return;
        }

        event.preventDefault();
        const nextLeft = drag.startLeft + event.clientX - drag.startClientX;
        const nextTop = drag.startTop + event.clientY - drag.startClientY;
        setDashboardWidgetPopupPosition(drag.popup, nextLeft, nextTop);
    }

    function handleDashboardWidgetPopupDragEnd(event) {
        const drag = activeWidgetPopupDrag;
        if (drag && event.pointerId === drag.pointerId) {
            event.preventDefault();
        }

        cancelDashboardWidgetPopupDrag();
    }

    function cancelDashboardWidgetPopupDrag() {
        if (activeWidgetPopupDrag?.popup?.content) {
            activeWidgetPopupDrag.popup.content.classList.remove('is-dashboard-widget-popup-dragging');
        }

        activeWidgetPopupDrag = null;
        document.removeEventListener('pointermove', handleDashboardWidgetPopupDragMove, true);
        document.removeEventListener('pointerup', handleDashboardWidgetPopupDragEnd, true);
        document.removeEventListener('pointercancel', handleDashboardWidgetPopupDragEnd, true);
    }

    function setDashboardWidgetPopupPosition(popup, left, top) {
        const canvasWidth = Math.max(popup.canvas.scrollWidth, popup.canvas.offsetWidth, popup.canvas.clientWidth);
        const canvasHeight = Math.max(popup.canvas.scrollHeight, popup.canvas.offsetHeight, popup.canvas.clientHeight);
        const popupRect = popup.content.getBoundingClientRect();
        const maxLeft = Math.max(0, canvasWidth - popupRect.width);
        const maxTop = Math.max(0, canvasHeight - popupRect.height);

        popup.content.style.left = `${Math.min(Math.max(0, left), maxLeft)}px`;
        popup.content.style.top = `${Math.min(Math.max(0, top), maxTop)}px`;
    }

    function bindDashboardWidgetPopupEvents() {
        document.addEventListener('pointerdown', handleDashboardWidgetPopupPointerDown, true);
        document.addEventListener('keydown', handleDashboardWidgetPopupKeyDown, true);
        window.addEventListener('resize', handleDashboardWidgetPopupResize, true);
        window.addEventListener('scroll', handleDashboardWidgetPopupScroll, true);
    }

    function unbindDashboardWidgetPopupEvents() {
        document.removeEventListener('pointerdown', handleDashboardWidgetPopupPointerDown, true);
        document.removeEventListener('keydown', handleDashboardWidgetPopupKeyDown, true);
        window.removeEventListener('resize', handleDashboardWidgetPopupResize, true);
        window.removeEventListener('scroll', handleDashboardWidgetPopupScroll, true);
    }

    function handleDashboardWidgetPopupPointerDown(event) {
        const popup = activeWidgetPopup;
        if (!popup) {
            return;
        }

        const target = event.target;
        if (popup.content.contains(target) || popup.anchor.contains(target)) {
            return;
        }

        closeDashboardWidgetPopup({ restoreFocus: false });
    }

    function handleDashboardWidgetPopupKeyDown(event) {
        if (event.key === 'Escape' && activeWidgetPopup) {
            closeDashboardWidgetPopup({ restoreFocus: true });
        }
    }

    function handleDashboardWidgetPopupResize() {
        closeDashboardWidgetPopup({ restoreFocus: false });
    }

    function handleDashboardWidgetPopupScroll(event) {
        if (event.target instanceof Node && activeWidgetPopup?.content.contains(event.target)) {
            return;
        }

        closeDashboardWidgetPopup({ restoreFocus: false });
    }

    window.ompDashboardWidgetPopups = {
        open: openDashboardWidgetPopup,
        close: closeDashboardWidgetPopup,
        isOpenFor: isDashboardWidgetPopupOpenFor
    };

    function initDashboard(root) {
        root.querySelectorAll('[data-dashboard-widget]').forEach(element => initializeModuleFragment(root, element));
        startModuleFragmentRefresh(root);
        const canvas = root.querySelector('[data-dashboard-canvas]');
        const editToggle = root.querySelector('[data-dashboard-edit-toggle]');
        const editLabel = root.querySelector('[data-dashboard-edit-label]');
        const saveButton = root.querySelector('[data-dashboard-save]');
        const addButton = root.querySelector('[data-dashboard-add-open]');
        const resetChangesButton = root.querySelector('[data-dashboard-reset-changes]');
        const alignToggle = root.querySelector('[data-dashboard-align-toggle]');
        const picker = root.querySelector('[data-widget-picker]');
        const token = root.querySelector('[data-dashboard-token-form] input[name="__RequestVerificationToken"]')?.value || '';

        // R8-P5-16: the role-switch confirmation was a fifth page-local copy of the same
        // window.confirm wiring. It is now the shared [data-omp-confirm] contract on the
        // form itself, which also gets the dialog's localized buttons -- the native one
        // renders OK/Cancel in the browser's language whatever the page says.

        if (!canvas || !editToggle || root.dataset.canEdit !== 'true') {
            if (canvas) {
                updateCanvasHeight(root, canvas);
                window.addEventListener('resize', () => updateCanvasHeight(root, canvas));
            }
            bindDashboardMusicPlayers(root);
            bindEntryListFilters(root);
            bindDashboardNotifications(root);
            return;
        }

        let isEditing = false;
        let maxOrder = getMaxOrder(canvas);
        const state = {
            alignToGrid: root.dataset.alignToGrid !== 'false',
            expandedCanvas: root.dataset.expandedCanvas === 'true',
            gridSize: parsePositiveInteger(root.dataset.gridSize, defaultGridSize),
            minCanvasHeight: parsePositiveInteger(root.dataset.minCanvasHeight, defaultMinCanvasHeight),
            bottomPadding: parsePositiveInteger(root.dataset.canvasBottomPadding, defaultBottomPadding),
            viewBottomPadding: parsePositiveInteger(root.dataset.canvasViewBottomPadding, defaultViewBottomPadding),
            emptyCanvasHeight: parsePositiveInteger(root.dataset.emptyCanvasHeight, defaultEmptyCanvasHeight),
            addedWidgetIds: new Set(),
            pendingRemovedWidgetIds: new Set(),
            nextTemporaryWidgetId: -1,
            savedSnapshot: null,
            savedSignature: '',
            savePromise: null,
            editCanvasWidth: 0,
            editCanvasHeight: 0,
            draftWriteTimer: 0,
            draftWriteSequence: 0,
            refreshIntervalSeconds: parseRefreshIntervalSeconds(root.dataset.refreshInterval)
        };
        bindModuleFragmentRefreshMenu(root, token, state);
        bindDashboardMenuPin(root);
        bindDashboardMenuDrag(root);
        const updateDirtyState = () => {
            const isDirty = updateDashboardDirtyState(root, canvas, state, saveButton);
            updateDashboardDraftState(root, canvas, state, isDirty);
            return isDirty;
        };

        updateAlignToGridState(root, alignToggle, state.alignToGrid);
        updateExpandedCanvasState(root, null, state.expandedCanvas);
        updateCanvasHeight(root, canvas, state);
        window.addEventListener('resize', () => updateCanvasHeight(root, canvas, state));
        bindDashboardBoxSelection(root, canvas);

        editToggle.addEventListener('click', async () => {
            if (isEditing) {
                if (state.savePromise) {
                    // Whoever started the save reports its error.
                    await state.savePromise.catch(() => {});
                    if (!isEditing) {
                        return;
                    }
                }

                if (!updateDirtyState()) {
                    setEditing(false);
                    return;
                }

                const choice = await requestDashboardDoneChoice(root);
                if (choice === 'save') {
                    try {
                        await saveDashboardChanges(root, canvas, token, state);
                        maxOrder = getMaxOrder(canvas);
                        // A change made during the save is still unsaved, so
                        // editing goes on until it is saved or discarded.
                        if (!updateDirtyState()) {
                            setEditing(false);
                        }
                    } catch (error) {
                        handleDashboardSaveError(root, error);
                    }
                } else if (choice === 'discard') {
                    const snapshot = state.savedSnapshot || captureDashboardSnapshot(canvas, state);
                    await resetDashboardChanges(root, canvas, token, state, snapshot, () => ++maxOrder, updateDirtyState);
                    maxOrder = snapshot.maxOrder;
                    setEditing(false);
                }

                return;
            }

            setEditing(true);
        });

        saveButton?.addEventListener('click', async () => {
            if (!updateDirtyState()) {
                return;
            }

            try {
                await saveDashboardChanges(root, canvas, token, state);
                maxOrder = getMaxOrder(canvas);
            } catch (error) {
                handleDashboardSaveError(root, error);
            }
        });

        addButton?.addEventListener('click', () => {
            if (!picker) {
                return;
            }

            openWidgetPicker(picker);
        });

        resetChangesButton?.addEventListener('click', async () => {
            const snapshot = state.savedSnapshot || captureDashboardSnapshot(canvas, state);
            await resetDashboardChanges(root, canvas, token, state, snapshot, () => ++maxOrder, updateDirtyState);
            maxOrder = snapshot.maxOrder;
            updateDirtyState();
        });

        alignToggle?.addEventListener('change', async () => {
            const next = alignToggle.checked;
            const previous = state.alignToGrid;
            updateAlignToGridState(root, alignToggle, next);
            state.alignToGrid = next;
            if (next) {
                snapAllWidgetsToGrid(canvas, state);
                updateCanvasHeight(root, canvas, state);
            }
            updateDirtyState();

            try {
                await saveDashboardPreferences(root, token, state);
            } catch (error) {
                state.alignToGrid = previous;
                updateAlignToGridState(root, alignToggle, state.alignToGrid);
                updateDirtyState();
                throw error;
            }
        });

        picker?.querySelector('[data-widget-picker-close]')?.addEventListener('click', () => {
            closePicker(picker);
        });

        picker?.addEventListener('close', () => {
            document.body.classList.remove('dashboard-widget-picker-open');
            // Escape closes the dialog without closePicker: the preview's player
            // (webamp and all) is let go of here, whichever way the dialog closed.
            const preview = picker.querySelector('[data-widget-picker-preview]');
            if (preview) {
                widgetPickerPreviewSequence += 1;
                clearWidgetPickerPreview(preview);
            }
        });

        bindWidgetPickerFilter(picker);
        bindWidgetPickerCompactToggle(picker);
        window.addEventListener('resize', () => syncWidgetPickerCompactMode(picker));

        picker?.addEventListener('click', (event) => {
            if (event.target === picker) {
                closePicker(picker);
            }
        });

        const addSelectedWidget = async () => {
            const option = getSelectedWidgetPickerOption(picker);
            if (!option) {
                return;
            }

            const widgetId = parseInt(option.dataset.widgetId || '0', 10);
            if (!widgetId) {
                return;
            }

            const widget = await postForm(root.dataset.addUrl, token, { widgetId });
            if (!widget) {
                return;
            }

            widget.title = option.dataset.widgetTitle || widget.title || '';
            const temporaryWidgetId = state.nextTemporaryWidgetId--;
            widget.userActiveWidgetId = temporaryWidgetId;
            widget.orderPriority = ++maxOrder;
            const offset = getNextWidgetOffset(canvas, state);
            widget.offsetTop = offset;
            widget.offsetLeft = offset;

            const element = createWidgetElement(root, widget);
            canvas.appendChild(element);
            snapWidgetToGrid(element, state);
            initializeModuleFragment(root, element);
            state.addedWidgetIds.add(temporaryWidgetId);
            bindWidget(root, canvas, element, token, () => ++maxOrder, state, updateDirtyState);
            bindEntryFavoriteToggles(root, element, token);
            bindEntryListFilters(element);
            bindDashboardMusicPlayers(element);
            bindDashboardNotifications(element);
            updateEmptyState(canvas);
            updateCanvasHeight(root, canvas, state);
            updateDirtyState();
            closePicker(picker);
            if (!isEditing) {
                setEditing(true);
            }
        };

        picker?.querySelector('[data-widget-picker-add]')?.addEventListener('click', addSelectedWidget);

        picker?.querySelectorAll('[data-widget-option]').forEach((option) => {
            option.addEventListener('keydown', (event) => {
                if (event.key !== 'Enter' && event.key !== ' ') {
                    return;
                }

                event.preventDefault();
                selectWidgetPickerOption(root, picker, option);
            });
            option.addEventListener('dblclick', addSelectedWidget);
            option.addEventListener('click', () => selectWidgetPickerOption(root, picker, option));
        });

        canvas.querySelectorAll('[data-dashboard-widget]').forEach((widget) => {
            bindWidget(root, canvas, widget, token, () => ++maxOrder, state, updateDirtyState);
        });
        bindEntryFavoriteToggles(root, root, token);
        bindEntryListFilters(root);
        bindDashboardMusicPlayers(root);
        bindDashboardNotifications(root);
        state.savedSnapshot = captureDashboardSnapshot(canvas, state);
        state.savedSignature = getDashboardSignature(canvas, state);
        updateDirtyState();
        initDashboardDraftPrompt(root, canvas, token, state, updateDirtyState, () => {
            if (!isEditing) {
                setEditing(true);
            }

            maxOrder = getMaxOrder(canvas);
            updateDirtyState();
        });

        function setEditing(next) {
            if (isEditing === next) {
                updateCanvasHeight(root, canvas, state);
                updateDirtyState();
                return;
            }

            if (next) {
                closeDashboardWidgetPopup({ restoreFocus: false });
            }

            isEditing = next;
            if (isEditing) {
                state.addedWidgetIds.clear();
                state.pendingRemovedWidgetIds.clear();
                state.savedSnapshot = captureDashboardSnapshot(canvas, state);
                state.savedSignature = getDashboardSignature(canvas, state);
                maxOrder = state.savedSnapshot.maxOrder;
            }

            root.classList.toggle('is-editing', isEditing);
            if (!isEditing) {
                clearWidgetSelection(root, canvas);
                state.editCanvasWidth = 0;
                state.editCanvasHeight = 0;
            }
            // The refresh submenu listens: left open, it would hold the tile row
            // fanned out the next time editing starts.
            root.dispatchEvent(new CustomEvent('dashboard:edit-mode', { detail: { editing: isEditing } }));
            editToggle.setAttribute('aria-pressed', isEditing ? 'true' : 'false');
            if (editLabel) {
                editLabel.textContent = '';
            }
            const buttonLabel = isEditing
                ? root.dataset.doneLabel || 'Done'
                : root.dataset.editLabel || 'Edit dashboard';
            editToggle.setAttribute('aria-label', buttonLabel);
            editToggle.title = buttonLabel;
            updateCanvasHeight(root, canvas, state);
            updateDirtyState();
        }
    }

    function bindWidget(root, canvas, widget, token, nextOrder, state, onChange = () => {}) {
        const removeButton = widget.querySelector('[data-widget-remove]');
        const resizeHandle = widget.querySelector('[data-widget-resize]');

        bindWidgetSettings(root, widget, onChange);
        bindWidgetTitlebarToggle(widget, onChange);
        applyWidgetSettings(widget);
        bindBlankWidgetRuntimeControls(root, canvas, widget, token, state);

        widget.addEventListener('pointerdown', (event) => {
            if (!root.classList.contains('is-editing') || event.button !== 0) {
                return;
            }

            if (event.target.closest('button, a, input, textarea, select, label, summary, [data-widget-resize], [data-widget-settings-panel], [data-widget-zoom-panel], [data-blank-widget-admin]')) {
                return;
            }

            event.preventDefault();
            const selectedWidgets = getSelectedWidgets(canvas);
            const movesSelection = selectedWidgets.length > 1 && widget.classList.contains('is-selected');
            if (movesSelection) {
                selectedWidgets.forEach((selectedWidget) => bringToFront(selectedWidget, nextOrder()));
            } else {
                if (!(selectedWidgets.length === 1 && widget.classList.contains('is-selected'))) {
                    clearWidgetSelection(root, canvas);
                }
                bringToFront(widget, nextOrder());
            }

            startDrag(root, canvas, widget, event, state, onChange);
        });

        resizeHandle?.addEventListener('pointerdown', (event) => {
            if (!root.classList.contains('is-editing') || event.button !== 0) {
                return;
            }

            if (getSelectedWidgets(canvas).length > 1 && widget.classList.contains('is-selected')) {
                return;
            }

            event.preventDefault();
            event.stopPropagation();
            bringToFront(widget, nextOrder());
            startResize(root, canvas, widget, event, state, onChange);
        });

        removeButton?.addEventListener('click', async (event) => {
            event.preventDefault();
            event.stopPropagation();

            const userActiveWidgetId = parseInt(widget.dataset.userActiveWidgetId || '0', 10);
            if (!userActiveWidgetId) {
                return;
            }

            if (userActiveWidgetId > 0) {
                state.pendingRemovedWidgetIds.add(userActiveWidgetId);
            }
            removeDashboardWidgetElement(widget);
            updateWidgetSelectionState(root, canvas);
            updateEmptyState(canvas);
            updateCanvasHeight(root, canvas, state);
            onChange();
        });

        // A middle click on a widget removes it while editing, the way a middle
        // click closes a browser tab: a shortcut to the remove button, nothing
        // more. Not on the widget's own controls (the same exclusions as the
        // drag above), so a middle click on a title-bar button stays a click on
        // that button. The press is taken too, so the browser does not start
        // its middle-button autoscroll.
        const isMiddleRemove = (event) => event.button === 1
            && !!removeButton
            && root.classList.contains('is-editing')
            && !event.target.closest('button, a, input, textarea, select, label, summary, [data-widget-resize], [data-widget-settings-panel], [data-widget-zoom-panel], [data-blank-widget-admin]');
        widget.addEventListener('mousedown', (event) => {
            if (isMiddleRemove(event)) {
                event.preventDefault();
            }
        });
        widget.addEventListener('auxclick', (event) => {
            if (isMiddleRemove(event)) {
                event.preventDefault();
                removeButton.click();
            }
        });
    }

    function bindDashboardBoxSelection(root, canvas) {
        if (canvas.dataset.dashboardBoxSelectionBound === 'true') {
            return;
        }

        canvas.dataset.dashboardBoxSelectionBound = 'true';
        canvas.addEventListener('pointerdown', (event) => {
            if (!root.classList.contains('is-editing') || event.button !== 0) {
                return;
            }

            if (event.target.closest('[data-dashboard-widget], button, a, input, textarea, select, summary')) {
                return;
            }

            event.preventDefault();

            const start = getCanvasPointerPosition(canvas, event);
            const selectionBox = document.createElement('div');
            selectionBox.className = 'dashboard-selection-box';
            selectionBox.setAttribute('aria-hidden', 'true');
            canvas.appendChild(selectionBox);
            canvas.setPointerCapture(event.pointerId);

            let moved = false;
            const move = (moveEvent) => {
                const current = getCanvasPointerPosition(canvas, moveEvent);
                moved = moved
                    || Math.abs(current.x - start.x) > 3
                    || Math.abs(current.y - start.y) > 3;
                const rect = normalizeSelectionRect(start, current);
                positionSelectionBox(selectionBox, rect);
                selectWidgetsInRect(root, canvas, rect);
            };

            const end = () => {
                selectionBox.remove();
                canvas.removeEventListener('pointermove', move);
                canvas.removeEventListener('pointerup', end);
                canvas.removeEventListener('pointercancel', end);

                if (!moved) {
                    clearWidgetSelection(root, canvas);
                } else {
                    updateWidgetSelectionState(root, canvas);
                }
            };

            canvas.addEventListener('pointermove', move);
            canvas.addEventListener('pointerup', end);
            canvas.addEventListener('pointercancel', end);
        });
    }

    function getCanvasPointerPosition(canvas, event) {
        const rect = canvas.getBoundingClientRect();
        return {
            x: event.clientX - rect.left + canvas.scrollLeft,
            y: event.clientY - rect.top + canvas.scrollTop
        };
    }

    function normalizeSelectionRect(start, current) {
        const left = Math.min(start.x, current.x);
        const top = Math.min(start.y, current.y);
        const right = Math.max(start.x, current.x);
        const bottom = Math.max(start.y, current.y);
        return {
            left,
            top,
            right,
            bottom,
            width: right - left,
            height: bottom - top
        };
    }

    function positionSelectionBox(selectionBox, rect) {
        selectionBox.style.left = `${rect.left}px`;
        selectionBox.style.top = `${rect.top}px`;
        selectionBox.style.width = `${rect.width}px`;
        selectionBox.style.height = `${rect.height}px`;
    }

    function selectWidgetsInRect(root, canvas, selectionRect) {
        canvas.querySelectorAll('[data-dashboard-widget]').forEach((widget) => {
            const rect = getWidgetCanvasRect(widget);
            setWidgetSelected(widget, rectsIntersect(selectionRect, rect));
        });
        updateWidgetSelectionState(root, canvas);
    }

    function getWidgetCanvasRect(widget) {
        const left = parsePixel(widget.style.left);
        const top = parsePixel(widget.style.top);
        return {
            left,
            top,
            right: left + widget.offsetWidth,
            bottom: top + widget.offsetHeight
        };
    }

    function rectsIntersect(left, right) {
        return left.left < right.right
            && left.right > right.left
            && left.top < right.bottom
            && left.bottom > right.top;
    }

    function getSelectedWidgets(canvas) {
        return Array.from(canvas.querySelectorAll('[data-dashboard-widget].is-selected'));
    }

    function setWidgetSelected(widget, selected) {
        widget.classList.toggle('is-selected', selected);
        if (selected) {
            widget.setAttribute('aria-selected', 'true');
        } else {
            widget.removeAttribute('aria-selected');
        }
    }

    function clearWidgetSelection(root, canvas) {
        getSelectedWidgets(canvas).forEach((widget) => setWidgetSelected(widget, false));
        updateWidgetSelectionState(root, canvas);
    }

    function updateWidgetSelectionState(root, canvas) {
        const selectedCount = getSelectedWidgets(canvas).length;
        root.classList.toggle('has-selected-widgets', selectedCount > 0);
        root.classList.toggle('has-multi-selected-widgets', selectedCount > 1);
        canvas.dataset.selectedWidgetCount = String(selectedCount);
    }

    function bindWidgetSettings(root, widget, onChange = () => {}) {
        const zoomToggle = widget.querySelector('[data-widget-zoom-toggle]');
        const zoomPanel = widget.querySelector('[data-widget-zoom-panel]');
        const toggle = widget.querySelector('[data-widget-settings-toggle]');
        const panel = widget.querySelector('[data-widget-settings-panel]');
        const closeSettingsPanel = (restoreFocus = false) => {
            if (panel && window.ompDashboardWidgetPopups?.isOpenFor?.(panel)) {
                window.ompDashboardWidgetPopups.close({ restoreFocus });
                return;
            }

            if (panel) {
                panel.hidden = true;
            }

            toggle?.setAttribute('aria-expanded', 'false');
        };

        const openSettingsPanel = () => {
            if (!toggle || !panel) {
                return;
            }

            const opened = window.ompDashboardWidgetPopups?.open?.({
                anchor: toggle,
                content: panel,
                ownerWidget: widget,
                ownerWidgetId: widget.dataset.userActiveWidgetId || '',
                placement: 'bottom-end',
                allowInEditMode: true,
                onClose: () => {
                    panel.hidden = true;
                    toggle.setAttribute('aria-expanded', 'false');
                }
            });

            if (!opened) {
                panel.hidden = false;
                toggle.setAttribute('aria-expanded', 'true');
            }
        };

        if (zoomToggle && zoomPanel && zoomToggle.dataset.dashboardWidgetSettingsBound !== 'true') {
            zoomToggle.dataset.dashboardWidgetSettingsBound = 'true';
            zoomToggle.addEventListener('click', (event) => {
                event.preventDefault();
                event.stopPropagation();
                const isOpen = zoomPanel.hidden;
                if (panel && isOpen) {
                    closeSettingsPanel(false);
                }

                zoomPanel.hidden = !isOpen;
                zoomToggle.setAttribute('aria-expanded', String(isOpen));
            });
        }

        if (toggle && panel && toggle.dataset.dashboardWidgetSettingsBound !== 'true') {
            toggle.dataset.dashboardWidgetSettingsBound = 'true';
            toggle.addEventListener('click', (event) => {
                event.preventDefault();
                event.stopPropagation();
                const isOpen = window.ompDashboardWidgetPopups?.isOpenFor?.(panel) || !panel.hidden;
                if (zoomPanel && !isOpen) {
                    zoomPanel.hidden = true;
                    zoomToggle?.setAttribute('aria-expanded', 'false');
                }

                if (isOpen) {
                    closeSettingsPanel(false);
                } else {
                    openSettingsPanel();
                }
            });
        }

        widget.querySelectorAll('[data-widget-int-data-control]').forEach((control) => {
            if (control.dataset.dashboardWidgetSettingsBound === 'true') {
                return;
            }

            control.dataset.dashboardWidgetSettingsBound = 'true';
            control.addEventListener('change', () => {
                widget.dataset.widgetIntData = normalizeWidgetDataValue(control.value);
                applyWidgetSettings(widget);
                onChange();
            });
        });

        widget.querySelectorAll('[data-widget-entry-filter-control]').forEach((control) => {
            if (control.dataset.dashboardWidgetSettingsBound === 'true') {
                return;
            }

            control.dataset.dashboardWidgetSettingsBound = 'true';
            control.addEventListener('change', () => {
                widget.dataset.widgetStringData = normalizeMainModuleFilterValue(control.value);
                applyWidgetSettings(widget);
                onChange();
            });
        });

        widget.querySelectorAll('[data-widget-preset-zoom-control]').forEach((control) => {
            if (control.dataset.dashboardWidgetSettingsBound === 'true') {
                return;
            }

            control.dataset.dashboardWidgetSettingsBound = 'true';
            control.addEventListener('change', () => {
                const preset = normalizePresetZoom(control.value);
                widget.dataset.widgetStringData = preset === 'default' ? '' : preset;
                applyWidgetSettings(widget);
                onChange();
            });
        });

        widget.querySelectorAll('[data-blank-widget-style-control]').forEach((control) => {
            if (control.dataset.dashboardWidgetSettingsBound === 'true') {
                return;
            }

            control.dataset.dashboardWidgetSettingsBound = 'true';
            control.addEventListener('change', () => {
                applyBlankWidgetStyleValue(widget, control.value);
                applyWidgetSettings(widget);
                onChange();
            });
        });

        if (isBlankWidgetPayload(widget.dataset.widgetPayload)) {
            refreshBlankWidgetImageOptions(root).catch(() => {});
        }

        widget.querySelectorAll('[data-widget-content-scale-control]').forEach((container) => {
            if (container.dataset.dashboardWidgetSettingsBound === 'true') {
                return;
            }

            container.dataset.dashboardWidgetSettingsBound = 'true';
            const range = container.querySelector('[data-widget-content-scale-range]');
            const input = container.querySelector('[data-widget-content-scale-input]');
            const reset = container.querySelector('[data-widget-content-scale-reset]');
            const setScale = (value, commit) => {
                widget.dataset.widgetContentScale = String(normalizeContentScale(value));
                applyWidgetSettings(widget);
                if (commit) {
                    onChange();
                }
            };

            range?.addEventListener('input', () => setScale(range.value, false));
            range?.addEventListener('change', () => setScale(range.value, true));
            input?.addEventListener('input', () => {
                if (parseNullableInteger(input.value) !== null) {
                    setScale(input.value, false);
                }
            });
            input?.addEventListener('change', () => setScale(input.value, true));
            input?.addEventListener('keydown', (event) => {
                if (event.key === 'Enter') {
                    event.preventDefault();
                    setScale(input.value, true);
                    input.blur();
                }
            });
            reset?.addEventListener('click', (event) => {
                event.preventDefault();
                event.stopPropagation();
                setScale(100, true);
            });
        });
    }

    function bindWidgetTitlebarToggle(widget, onChange = () => {}) {
        const toggle = widget.querySelector('[data-widget-titlebar-toggle]');
        if (!toggle || toggle.dataset.dashboardWidgetTitlebarBound === 'true') {
            return;
        }

        toggle.dataset.dashboardWidgetTitlebarBound = 'true';
        toggle.addEventListener('click', (event) => {
            event.preventDefault();
            event.stopPropagation();
            const next = widget.dataset.widgetTitlebarHidden !== 'true';
            widget.dataset.widgetTitlebarHidden = next ? 'true' : 'false';
            applyWidgetSettings(widget);
            onChange();
        });
    }

    function applyWidgetSettings(widget) {
        const contentScale = normalizeContentScale(widget.dataset.widgetContentScale);
        widget.dataset.widgetContentScale = String(contentScale);
        const usesPresetZoom = isPresetZoomWidgetPayload(widget.dataset.widgetPayload);
        widget.style.setProperty('--dashboard-widget-content-scale-factor', formatScaleFactor(usesPresetZoom ? 100 : contentScale));
        syncWidgetContentScaleControls(widget, contentScale);
        if (usesPresetZoom) {
            const presetZoom = getWidgetPresetZoom(widget);
            widget.dataset.widgetPresetZoom = presetZoom;
            widget.dataset.widgetStringData = presetZoom === 'default' ? '' : presetZoom;
            if (widget.dataset.widgetPayload === 'admin-overview') {
                widget.dataset.widgetIntData = '0';
            }
            widget.querySelectorAll('[data-widget-preset-zoom-control]').forEach((control) => {
                control.value = presetZoom;
            });
        } else {
            widget.dataset.widgetPresetZoom = '';
        }
        const hideTitlebar = widget.dataset.widgetTitlebarHidden === 'true';
        widget.classList.toggle('is-titlebar-hidden', hideTitlebar);
        widget.querySelectorAll('[data-widget-titlebar-toggle]').forEach((button) => {
            button.setAttribute('aria-pressed', hideTitlebar ? 'true' : 'false');
        });

        if (widget.dataset.widgetPayload === 'weekday-date') {
            const hideWeekNumber = parseNullableInteger(widget.dataset.widgetIntData) === 1;
            widget.querySelectorAll('.dashboard-date-widget__week').forEach((week) => {
                week.hidden = hideWeekNumber;
            });
            widget.querySelectorAll('[data-widget-int-data-control]').forEach((control) => {
                control.value = hideWeekNumber ? '1' : '0';
            });
            return;
        }

        if (widget.dataset.widgetPayload === 'admin-overview') {
            const size = normalizeAdminOverviewSize(widget.dataset.widgetIntData);
            widget.dataset.widgetIntData = String(size);
            widget.querySelectorAll('[data-widget-int-data-control]').forEach((control) => {
                control.value = String(size);
            });
            return;
        }

        if (isColumnCountWidgetPayload(widget.dataset.widgetPayload)) {
            const columns = normalizeColumnCount(widget.dataset.widgetIntData);
            widget.dataset.widgetColumns = String(columns);
            widget.querySelectorAll('[data-widget-int-data-control]').forEach((control) => {
                control.value = String(columns);
            });
        }

        if (isMainModuleFilterWidgetPayload(widget.dataset.widgetPayload)) {
            const filterMode = normalizeMainModuleFilterValue(widget.dataset.widgetStringData);
            widget.dataset.widgetStringData = filterMode;
            widget.querySelectorAll('[data-widget-entry-filter-control]').forEach((control) => {
                control.value = filterMode;
            });
            widget.querySelectorAll('[data-dashboard-entry-list]').forEach(applyEntryListFilter);
            return;
        }

        if (isColumnCountWidgetPayload(widget.dataset.widgetPayload)) {
            return;
        }

        if (isBlankWidgetPayload(widget.dataset.widgetPayload)) {
            const imageId = normalizeBlankWidgetImageId(widget.dataset.widgetStringData);
            const variant = normalizeBlankWidgetVariant(widget.dataset.widgetIntData);
            widget.dataset.widgetStringData = imageId > 0 ? String(imageId) : '';
            widget.dataset.widgetIntData = imageId > 0 ? '' : variant > 0 ? String(variant) : '';
            syncBlankWidgetStyleControls(widget, imageId > 0 ? 0 : variant, imageId);
            renderBlankWidgetVariant(widget, imageId > 0 ? 0 : variant, imageId);
        }
    }

    function bindEntryFavoriteToggles(root, scope, token) {
        scope.querySelectorAll('[data-dashboard-entry-favorite-toggle]').forEach((button) => {
            if (button.dataset.dashboardFavoriteBound === 'true') {
                return;
            }

            button.dataset.dashboardFavoriteBound = 'true';
            button.addEventListener('click', async (event) => {
                event.preventDefault();
                event.stopPropagation();

                const row = button.closest('[data-dashboard-entry-row]');
                const entryKey = row?.dataset.entryKey || '';
                if (!entryKey || button.disabled) {
                    return;
                }

                button.disabled = true;
                try {
                    const payload = await postForm(root.dataset.favoriteToggleUrl, token, { entryKey });
                    if (payload?.entryKey) {
                        const enrichedPayload = enrichFavoritePayloadFromRow(payload, row);
                        updateDashboardEntryFavoriteState(root, enrichedPayload.entryKey, enrichedPayload.isFavorite, row, enrichedPayload);
                        dispatchFavoriteChanged(enrichedPayload);
                    }
                } finally {
                    button.disabled = false;
                }
            });
        });
    }

    function updateDashboardEntryFavoriteState(root, entryKey, isFavorite, sourceRow, payload) {
        getEntryRows(root, entryKey).forEach((row) => {
            updateEntryRowFavoriteState(root, row, isFavorite);
        });

        const token = root.querySelector('[data-dashboard-token-form] input[name="__RequestVerificationToken"]')?.value || '';
        const source = findSourceEntryRow(root, entryKey, sourceRow);

        [...getEntryLists(root, 'favorites'), ...getEntryLists(root, 'combo-favorites')].forEach((list) => {
            const existing = Array.from(list.querySelectorAll('[data-dashboard-entry-row]'))
                .find((row) => row.dataset.entryKey === entryKey);

            if (isFavorite && !existing) {
                if (source) {
                    const clone = source.cloneNode(true);
                    clone.querySelectorAll('[data-dashboard-entry-favorite-toggle]').forEach((button) => {
                        delete button.dataset.dashboardFavoriteBound;
                    });
                    updateEntryRowFavoriteState(root, clone, true);
                    list.appendChild(clone);
                    bindEntryFavoriteToggles(root, clone, token);
                } else if (payload) {
                    const row = createEntryRowFromFavoritePayload(root, payload, true);
                    if (row) {
                        list.appendChild(row);
                        bindEntryFavoriteToggles(root, row, token);
                    }
                }
            }

            if (!isFavorite) {
                list.querySelectorAll('[data-dashboard-entry-row]').forEach((row) => {
                    if (row.dataset.entryKey === entryKey) {
                        row.remove();
                    }
                });
            }

            applyEntryListFilter(list);
            updateEntryListEmptyState(list);
        });

        getEntryLists(root, 'combo-all').forEach((list) => {
            const existing = Array.from(list.querySelectorAll('[data-dashboard-entry-row]'))
                .find((row) => row.dataset.entryKey === entryKey);

            if (isFavorite) {
                list.querySelectorAll('[data-dashboard-entry-row]').forEach((row) => {
                    if (row.dataset.entryKey === entryKey) {
                        row.remove();
                    }
                });
            } else if (!existing) {
                if (source) {
                    const clone = source.cloneNode(true);
                    clone.querySelectorAll('[data-dashboard-entry-favorite-toggle]').forEach((button) => {
                        delete button.dataset.dashboardFavoriteBound;
                    });
                    updateEntryRowFavoriteState(root, clone, false);
                    list.appendChild(clone);
                    bindEntryFavoriteToggles(root, clone, token);
                } else if (payload) {
                    const row = createEntryRowFromFavoritePayload(root, payload, false);
                    if (row) {
                        list.appendChild(row);
                        bindEntryFavoriteToggles(root, row, token);
                    }
                }
            }

            applyEntryListFilter(list);
            updateEntryListEmptyState(list);
        });
    }

    function normalizeFavoritePayload(payload) {
        if (!payload?.entryKey) {
            return null;
        }

        return {
            source: payload.source || '',
            isFavorite: !!payload.isFavorite,
            entryKey: payload.entryKey || '',
            appInstanceId: payload.appInstanceId || '',
            href: payload.href || '',
            groupTitle: payload.groupTitle || '',
            entryTitle: payload.entryTitle || '',
            contextName: payload.contextName || payload.groupTitle || '',
            label: payload.label || '',
            description: payload.description || '',
            logoUrl: payload.logoUrl || '',
            logoFallback: payload.logoFallback || ''
        };
    }

    function enrichFavoritePayloadFromRow(payload, row) {
        const normalized = normalizeFavoritePayload(payload);
        if (!normalized || !row) {
            return normalized;
        }

        normalized.href = normalized.href || row.dataset.entryHref || '';
        normalized.entryTitle = normalized.entryTitle || row.dataset.entryTitle || '';
        normalized.contextName = normalized.contextName || row.dataset.entryContext || '';
        normalized.groupTitle = normalized.groupTitle || normalized.contextName;
        normalized.description = normalized.description || row.dataset.entryDescription || '';
        normalized.logoUrl = normalized.logoUrl || row.dataset.entryLogoUrl || '';
        normalized.logoFallback = normalized.logoFallback || row.dataset.entryLogoFallback || '';
        normalized.label = normalized.label || normalized.entryTitle || row.dataset.entryTitle || normalized.entryKey;
        return normalized;
    }

    function dispatchFavoriteChanged(payload) {
        const normalized = normalizeFavoritePayload(payload);
        if (!normalized) {
            return;
        }

        normalized.source = 'dashboard';
        window.dispatchEvent(new CustomEvent(favoriteChangedEvent, { detail: normalized }));
    }

    function createEntryRowFromFavoritePayload(root, payload, isFavorite = true) {
        const normalized = normalizeFavoritePayload(payload);
        if (!normalized) {
            return null;
        }

        const title = normalized.entryTitle || normalized.label || normalized.entryKey;
        const contextName = normalized.contextName || normalized.groupTitle || '';
        const href = normalized.href || '#';
        const logoFallback = normalized.logoFallback || buildLogoFallback(title);
        const row = document.createElement('div');
        row.className = 'dashboard-entry-list__row';
        row.setAttribute('data-dashboard-entry-row', '');
        row.dataset.entryKey = normalized.entryKey;
        row.dataset.entryTitle = title;
        row.dataset.entryContext = contextName;
        row.dataset.entryDescription = normalized.description;
        row.dataset.entryHref = href;
        row.dataset.entryLogoUrl = normalized.logoUrl;
        row.dataset.entryLogoFallback = logoFallback;

        const link = document.createElement('a');
        link.className = 'dashboard-entry-list__item';
        // The entry list is rebuilt from payloads that can arrive over the push channel, so the
        // href gets the same treatment as the top bar's rows (R8-P1-3). '#' keeps the row
        // clickable-looking but inert rather than silently dropping the entry.
        link.href = isSafeFavoriteHref(href) ? href : '#';

        const logo = document.createElement('span');
        logo.className = 'dashboard-entry-list__logo';
        if (normalized.logoUrl) {
            const image = document.createElement('img');
            image.src = normalized.logoUrl;
            image.alt = '';
            logo.appendChild(image);
        } else {
            const fallback = document.createElement('span');
            fallback.textContent = logoFallback;
            logo.appendChild(fallback);
        }

        const text = document.createElement('span');
        text.className = 'dashboard-entry-list__text';

        const titleElement = document.createElement('span');
        titleElement.className = 'dashboard-entry-list__title';
        titleElement.textContent = title;
        text.appendChild(titleElement);

        if (contextName) {
            const context = document.createElement('span');
            context.className = 'dashboard-entry-list__context';
            context.textContent = contextName;
            text.appendChild(context);
        }

        if (normalized.description) {
            const description = document.createElement('span');
            description.className = 'dashboard-entry-list__description';
            description.textContent = normalized.description;
            text.appendChild(description);
        }

        link.appendChild(logo);
        link.appendChild(text);

        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'dashboard-entry-list__favorite-toggle is-favorite';
        button.setAttribute('data-dashboard-entry-favorite-toggle', '');
        row.appendChild(link);
        row.appendChild(button);
        updateEntryRowFavoriteState(root, row, isFavorite);
        return row;
    }

    function buildLogoFallback(title) {
        const parts = String(title || '').trim().split(/\s+/).filter(Boolean);
        if (parts.length === 0) {
            return '?';
        }

        return parts.slice(0, 2).map((part) => part[0]).join('').toUpperCase();
    }

    function handleExternalFavoriteChanged(event) {
        const payload = normalizeFavoritePayload(event.detail);
        if (!payload || payload.source === 'dashboard') {
            return;
        }

        document.querySelectorAll('[data-dashboard-root]').forEach((root) => {
            updateDashboardEntryFavoriteState(root, payload.entryKey, payload.isFavorite, null, payload);
        });
    }

    function updateEntryRowFavoriteState(root, row, isFavorite) {
        row.querySelectorAll('[data-dashboard-entry-favorite-toggle]').forEach((button) => {
            const label = isFavorite
                ? root.dataset.removeFavoriteLabel || 'Remove favorite'
                : root.dataset.addFavoriteLabel || 'Add favorite';
            button.classList.toggle('is-favorite', isFavorite);
            button.textContent = isFavorite ? '★' : '☆';
            button.title = label;
            button.setAttribute('aria-label', label);
        });
    }

    function findSourceEntryRow(root, entryKey, fallback) {
        const allRows = [...getEntryLists(root, 'all'), ...getEntryLists(root, 'combo-all')]
            .flatMap((list) => Array.from(list.querySelectorAll('[data-dashboard-entry-row]')));
        return allRows.find((row) => row.dataset.entryKey === entryKey)
            || fallback
            || getEntryRows(root, entryKey)[0]
            || null;
    }

    function getEntryRows(root, entryKey) {
        const selector = `[data-dashboard-entry-row][data-entry-key="${cssEscape(entryKey)}"]`;
        return [
            ...root.querySelectorAll(selector),
            ...getTemplateContentMatches(root, selector)
        ];
    }

    function getEntryLists(root, kind) {
        const selector = `[data-dashboard-entry-list][data-dashboard-entry-list-kind="${kind}"]`;
        return [
            ...root.querySelectorAll(selector),
            ...getTemplateContentMatches(root, selector)
        ];
    }

    function getTemplateContentMatches(root, selector) {
        return Array.from(root.querySelectorAll('template[data-dashboard-widget-template]'))
            .flatMap((template) => Array.from(template.content.querySelectorAll(selector)));
    }

    function updateEntryListEmptyState(list) {
        const empty = list.querySelector('[data-dashboard-entry-list-empty]');
        if (empty) {
            const combo = list.closest('[data-dashboard-entry-combo-list]');
            const comboFilter = combo?.querySelector('[data-dashboard-entry-filter]');
            if (combo && normalizeSearchText(comboFilter?.value || '').length > 0) {
                const comboLists = Array.from(combo.querySelectorAll('[data-dashboard-entry-list]'));
                const anyVisible = comboLists.some((comboList) => Array.from(comboList.querySelectorAll('[data-dashboard-entry-row]'))
                    .some((row) => !row.hidden));
                comboLists.forEach((comboList, index) => {
                    const comboEmpty = comboList.querySelector('[data-dashboard-entry-list-empty]');
                    if (comboEmpty) {
                        comboEmpty.hidden = anyVisible || index > 0;
                    }
                });
                return;
            }

            empty.hidden = Array.from(list.querySelectorAll('[data-dashboard-entry-row]'))
                .some((row) => !row.hidden);
        }
    }

    function bindEntryListFilters(scope) {
        scope.querySelectorAll('[data-dashboard-entry-filter]').forEach((input) => {
            if (input.dataset.dashboardEntryFilterBound === 'true') {
                return;
            }

            input.dataset.dashboardEntryFilterBound = 'true';
            input.addEventListener('input', () => {
                getFilterLists(input).forEach(applyEntryListFilter);
            });
            getFilterLists(input).forEach(applyEntryListFilter);
        });
    }

    function getFilterLists(input) {
        const combo = input.closest('[data-dashboard-entry-combo-list]');
        if (combo) {
            return Array.from(combo.querySelectorAll('[data-dashboard-entry-list]'));
        }

        const list = input.closest('[data-dashboard-entry-list]');
        return list ? [list] : [];
    }

    function applyEntryListFilter(list) {
        const filterInput = list.closest('[data-dashboard-entry-combo-list]')?.querySelector('[data-dashboard-entry-filter]')
            || list.querySelector('[data-dashboard-entry-filter]');
        const query = normalizeSearchText(filterInput?.value || '');
        const isFiltering = query.length > 0;
        const widget = list.closest('[data-dashboard-widget]');
        const mainOnly = isMainModuleFilterWidgetPayload(widget?.dataset?.widgetPayload)
            && normalizeMainModuleFilterValue(widget?.dataset?.widgetStringData) === 'main-only';

        list.querySelectorAll('[data-dashboard-entry-row]').forEach((row) => {
            const hiddenBySearch = isFiltering && !getEntryRowSearchText(row).includes(query);
            const hiddenByMainOnly = mainOnly && row.dataset.entryIsChild === 'true';
            row.hidden = hiddenBySearch || hiddenByMainOnly;
        });

        list.querySelectorAll('[data-dashboard-entry-list-section]').forEach((section) => {
            section.hidden = isFiltering;
        });
        updateEntryListEmptyState(list);
    }

    function getEntryRowSearchText(row) {
        return normalizeSearchText([
            row.dataset.entryTitle,
            row.dataset.entryContext,
            row.dataset.entryDescription,
            row.dataset.entryHref,
            row.dataset.entryKey,
            row.textContent
        ].join(' '));
    }

    function bindDashboardNotifications(scope) {
        const feeds = [];
        if (scope?.matches?.('[data-dashboard-notification-feed]')) {
            feeds.push(scope);
        }

        scope?.querySelectorAll?.('[data-dashboard-notification-feed]').forEach((feed) => {
            feeds.push(feed);
        });

        feeds.forEach(initDashboardNotificationFeed);
    }

    function initDashboardNotificationFeed(feed) {
        if (!feed || feed.dataset.dashboardNotificationFeedBound === 'true') {
            return;
        }

        feed.dataset.dashboardNotificationFeedBound = 'true';
        bindDashboardNotificationForms(feed);
        updateDashboardNotificationEmptyState(feed);

        if (feed.dataset.canUseNotifications !== 'true') {
            return;
        }

        feed.addEventListener('scroll', () => {
            if (feed.scrollTop + feed.clientHeight >= feed.scrollHeight - 80) {
                loadMoreDashboardNotifications(feed);
            }
        });

        const list = feed.querySelector('[data-dashboard-notification-list]');
        if (list && !list.querySelector('[data-dashboard-notification-form]')) {
            loadMoreDashboardNotifications(feed);
        }
    }

    function bindDashboardNotificationForms(scope) {
        scope.querySelectorAll('[data-dashboard-notification-form]').forEach((form) => {
            if (form.dataset.dashboardNotificationFormBound === 'true') {
                return;
            }

            form.dataset.dashboardNotificationFormBound = 'true';
            const submitForm = async (event) => {
                if (event) {
                    event.preventDefault();
                    event.stopPropagation();
                }

                if (form.dataset.dashboardNotificationSubmitting === 'true') {
                    return;
                }

                form.dataset.dashboardNotificationSubmitting = 'true';
                const root = form.closest('[data-dashboard-root]');
                const token = root?.querySelector('[data-dashboard-token-form] input[name="__RequestVerificationToken"]')?.value || '';
                const notificationId = form.dataset.notificationId || form.querySelector('input[name="notificationId"]')?.value || '';
                if (!root || !notificationId) {
                    form.dataset.dashboardNotificationSubmitting = 'false';
                    return;
                }

                try {
                    const payload = await postForm(form.action, token, { notificationId });
                    markDashboardNotificationRead(root, notificationId, payload?.unreadCount);
                    const destinationUrl = payload?.destinationUrl || form.querySelector('[data-destination-url]')?.dataset.destinationUrl || '';
                    // portal-topbar.js grinds the identical flow through isSafeLocalDestination
                    // (R3-E6); this file had no such helper at all, and the server only filters
                    // the toast targetUrl -- so the same notification row was safe in the top bar
                    // and executed here (R8-P1-2).
                    if (isSafeLocalDestination(destinationUrl)) {
                        window.location.href = destinationUrl;
                    }
                } catch (error) {
                    handleDashboardSaveError(root, error);
                } finally {
                    form.dataset.dashboardNotificationSubmitting = 'false';
                }
            };

            form.addEventListener('submit', submitForm);
            form.querySelector('button[type="submit"]')?.addEventListener('click', submitForm);
        });
    }

    function markDashboardNotificationRead(root, notificationId, unreadCount) {
        setDashboardNotificationRowsRead(root, notificationId, false);

        window.dispatchEvent(new CustomEvent(notificationChangedEvent, {
            detail: {
                source: 'dashboard',
                notificationId: String(notificationId),
                unreadCount: Number.isFinite(Number(unreadCount)) ? Number(unreadCount) : null
            }
        }));
    }

    function setDashboardNotificationRowsRead(root, notificationId, allRead) {
        root.querySelectorAll('[data-dashboard-notification-form]').forEach((form) => {
            if (!allRead && form.dataset.notificationId !== String(notificationId)) {
                return;
            }

            form.classList.remove('is-unread');
            form.classList.add('is-read');
        });
    }

    function handleExternalNotificationChanged(event) {
        const detail = event.detail || {};
        const notificationId = String(detail.notificationId || '');
        document.querySelectorAll('[data-dashboard-root]').forEach((root) => {
            if (detail.allRead) {
                setDashboardNotificationRowsRead(root, '', true);
                return;
            }

            if (notificationId) {
                setDashboardNotificationRowsRead(root, notificationId, false);
            }
        });
    }

    function isPushNotificationMode() {
        const topbar = document.querySelector('[data-portal-topbar-root]');
        return (topbar?.getAttribute('data-notification-update-mode') || '').toLowerCase() === 'push';
    }

    function isDashboardMessageComposerFocused() {
        if (!document.hasFocus()) {
            return false;
        }

        const active = document.activeElement;
        return !!(active
            && typeof active.closest === 'function'
            && active.closest('[data-message-thread-composer]'));
    }

    async function refreshDashboardNotificationFeed(feed) {
        if (!feed || feed.dataset.notificationLoading === 'true') {
            return;
        }

        const list = feed.querySelector('[data-dashboard-notification-list]');
        if (!list) {
            return;
        }

        const previousScrollTop = feed.scrollTop || 0;
        list.innerHTML = '';
        feed.dataset.notificationEnd = 'false';
        updateDashboardNotificationEmptyState(feed);
        setDashboardNotificationLazyState(feed, false, false);

        await loadMoreDashboardNotifications(feed);
        if (feed.isConnected) {
            feed.scrollTop = previousScrollTop;
        }
    }

    async function refreshDashboardMessageConversations(widget) {
        const loadUrl = widget?.dataset?.loadUrl || '';
        if (!loadUrl) {
            return;
        }

        try {
            const response = await fetch(loadUrl, {
                method: 'GET',
                credentials: 'same-origin',
                cache: 'no-store',
                headers: {
                    'Accept': 'text/html',
                    'X-Requested-With': 'XMLHttpRequest'
                }
            });

            if (!response.ok) {
                return;
            }

            const html = await response.text();
            const template = document.createElement('template');
            template.innerHTML = html.trim();
            const next = template.content.querySelector('[data-dashboard-message-conversations]');
            if (!next) {
                return;
            }

            widget.replaceWith(next);
        } catch (error) {
            if (window.console && typeof window.console.warn === 'function') {
                window.console.warn('OMP dashboard message conversation refresh failed.', error);
            }
        }
    }

    function scheduleDashboardNotificationRefresh() {
        if (dashboardNotificationRefreshTimer) {
            window.clearTimeout(dashboardNotificationRefreshTimer);
        }

        dashboardNotificationRefreshTimer = window.setTimeout(() => {
            dashboardNotificationRefreshTimer = 0;
            document.querySelectorAll('[data-dashboard-notification-feed]').forEach((feed) => {
                refreshDashboardNotificationFeed(feed).catch(() => {});
            });
        }, pushRefreshDebounceMs);
    }

    function scheduleDashboardMessageRefresh() {
        if (dashboardMessageRefreshTimer) {
            window.clearTimeout(dashboardMessageRefreshTimer);
        }

        dashboardMessageRefreshTimer = window.setTimeout(() => {
            dashboardMessageRefreshTimer = 0;
            document.querySelectorAll('[data-dashboard-message-conversations]').forEach((widget) => {
                refreshDashboardMessageConversations(widget).catch(() => {});
            });
        }, pushRefreshDebounceMs);
    }

    function handleDashboardPushEvent(event) {
        if (!isPushNotificationMode()) {
            return;
        }

        const detail = event?.detail || {};
        const category = String(detail.category || detail.envelope?.category || '').toLowerCase();

        if (category === pushNotificationCategory) {
            scheduleDashboardNotificationRefresh();
            return;
        }

        if (category === pushMessageCategory) {
            scheduleDashboardMessageRefresh();
            if (!isDashboardMessageComposerFocused()) {
                window.ompToastSound?.playMessage(false);
            }
        }
    }

    function getDashboardNotificationCursor(feed) {
        const rows = feed.querySelectorAll('[data-dashboard-notification-form]');
        if (rows.length === 0) {
            return null;
        }

        const last = rows[rows.length - 1];
        return {
            beforeCreatedAt: last.dataset.notificationCreatedAt || '',
            beforeNotificationId: last.dataset.notificationId || ''
        };
    }

    async function loadMoreDashboardNotifications(feed) {
        const list = feed.querySelector('[data-dashboard-notification-list]');
        const loadUrl = feed.dataset.loadUrl || '';
        if (!list || !loadUrl || feed.dataset.notificationLoading === 'true' || feed.dataset.notificationEnd === 'true') {
            return;
        }

        const url = new URL(loadUrl, window.location.href);
        url.searchParams.set('limit', feed.dataset.pageSize || '20');
        const cursor = getDashboardNotificationCursor(feed);
        if (cursor && cursor.beforeCreatedAt && cursor.beforeNotificationId) {
            url.searchParams.set('beforeCreatedAt', cursor.beforeCreatedAt);
            url.searchParams.set('beforeNotificationId', cursor.beforeNotificationId);
        }

        feed.dataset.notificationLoading = 'true';
        setDashboardNotificationLazyState(feed, true, false);
        try {
            const response = await fetch(url.toString(), {
                credentials: 'same-origin',
                headers: {
                    'Accept': 'application/json',
                    'X-Requested-With': 'XMLHttpRequest'
                }
            });

            if (response.status === 401 || response.status === 403 || isDashboardLoginRedirect(response)) {
                throw createDashboardRequestError('auth', `Notification list failed with status ${response.status}.`, response.status);
            }

            if (!response.ok) {
                throw createDashboardRequestError('server', `Notification list failed with status ${response.status}.`, response.status);
            }

            const payload = await response.json();
            const items = Array.isArray(payload?.items) ? payload.items : [];
            items.forEach((item) => {
                list.appendChild(createDashboardNotificationForm(feed, item));
            });
            bindDashboardNotificationForms(feed);
            if (!payload?.hasMore || items.length === 0) {
                feed.dataset.notificationEnd = 'true';
            }
            updateDashboardNotificationEmptyState(feed);
            setDashboardNotificationLazyState(feed, false, feed.dataset.notificationEnd === 'true' && !!list.querySelector('[data-dashboard-notification-form]'));
        } catch (error) {
            const root = feed.closest('[data-dashboard-root]');
            if (root) {
                handleDashboardSaveError(root, error);
            }
            setDashboardNotificationLazyState(feed, false, false);
        } finally {
            feed.dataset.notificationLoading = 'false';
        }
    }

    function createDashboardNotificationForm(feed, item) {
        const form = document.createElement('form');
        form.method = 'post';
        form.action = feed.dataset.markReadUrl || '/notifications/mark-read';
        form.className = `dashboard-notification-feed__form ${item?.isUnread ? 'is-unread' : 'is-read'}`;
        form.dataset.dashboardNotificationForm = '';
        form.setAttribute('data-enhance', 'false');
        form.dataset.notificationId = String(item?.notificationId || '');
        form.dataset.notificationCreatedAt = item?.createdAt || '';

        const input = document.createElement('input');
        input.type = 'hidden';
        input.name = 'notificationId';
        input.value = String(item?.notificationId || '');
        form.appendChild(input);

        const button = document.createElement('button');
        button.type = 'submit';
        button.className = `dashboard-notification-feed__row dashboard-notification-feed__row--${notificationLevelClass(item?.level)}`;
        button.dataset.destinationUrl = item?.destinationUrl || '';

        const icon = document.createElement('span');
        icon.className = 'dashboard-notification-feed__icon';
        icon.setAttribute('aria-hidden', 'true');
        if (item?.callerIcon) {
            const image = document.createElement('img');
            image.src = item.callerIcon;
            image.alt = '';
            icon.appendChild(image);
        } else {
            const fallback = document.createElement('span');
            fallback.textContent = notificationCallerText(item);
            icon.appendChild(fallback);
        }

        const copy = document.createElement('span');
        copy.className = 'dashboard-notification-feed__copy';
        const title = document.createElement('span');
        title.className = 'dashboard-notification-feed__title';
        title.textContent = item?.title || '';
        const content = document.createElement('span');
        content.className = 'dashboard-notification-feed__content';
        content.textContent = item?.content || '';
        const meta = document.createElement('span');
        meta.className = 'dashboard-notification-feed__meta';
        meta.textContent = formatNotificationTime(item?.createdAt);
        copy.append(title, content, meta);
        button.append(icon, copy);
        form.appendChild(button);
        return form;
    }

    function notificationCallerText(item) {
        const source = String(item?.callerDisplayName || item?.callerKey || '').trim();
        return source ? source[0].toUpperCase() : '!';
    }

    function notificationLevelClass(level) {
        const normalized = String(level || 'info').toLowerCase();
        return /^(info|success|warning|error)$/.test(normalized) ? normalized : 'info';
    }

    function formatNotificationTime(value) {
        if (!value) {
            return '';
        }

        const date = new Date(value);
        if (Number.isNaN(date.getTime())) {
            return '';
        }

        return window.OmpTime.formatUtc(value);
    }

    function setDashboardNotificationLazyState(feed, loading, ended) {
        const loadingEl = feed.querySelector('[data-dashboard-notification-loading]');
        const endEl = feed.querySelector('[data-dashboard-notification-end]');
        if (loadingEl) {
            loadingEl.hidden = !loading;
        }

        if (endEl) {
            endEl.hidden = !ended;
        }
    }

    function updateDashboardNotificationEmptyState(feed) {
        const empty = feed.querySelector('[data-dashboard-notification-empty]');
        const list = feed.querySelector('[data-dashboard-notification-list]');
        if (empty && list) {
            empty.hidden = !!list.querySelector('[data-dashboard-notification-form]');
        }
    }

    function bindDashboardMusicPlayers(scope) {
        getDashboardMusicPlayers(scope).forEach((player) => {
            if (player.dataset.dashboardMusicBound === 'true') {
                return;
            }

            player.dataset.dashboardMusicBound = 'true';
            initDashboardMusicPlayer(player);
        });
    }

    async function initDashboardMusicPlayer(player) {
        if (player.dataset.musicMode === 'webamp'
                && await initDashboardWebampPlayer(player)) {
            return;
        }

        const audio = player.querySelector('[data-music-audio]');
        const title = player.querySelector('[data-music-title]');
        const artist = player.querySelector('[data-music-artist]');
        const attribution = player.querySelector('[data-music-attribution]');
        const status = player.querySelector('[data-music-status]');
        const seek = player.querySelector('[data-music-seek]');
        const current = player.querySelector('[data-music-current]');
        const duration = player.querySelector('[data-music-duration]');
        const play = player.querySelector('[data-music-play]');
        const previous = player.querySelector('[data-music-previous]');
        const next = player.querySelector('[data-music-next]');
        const shuffle = player.querySelector('[data-music-shuffle]');
        const loop = player.querySelector('[data-music-loop]');
        const files = player.querySelector('[data-music-files]');
        const adminOpen = player.querySelector('[data-music-admin-open]');
        if (!audio || !play) {
            return;
        }

        const state = {
            tracks: [],
            index: 0,
            shuffle: false,
            loop: false,
            seeking: false,
            errorAdvanceTimer: null,
            errorAdvanceToken: 0
        };

        const cancelErrorAdvance = () => {
            state.errorAdvanceToken += 1;
            if (state.errorAdvanceTimer) {
                window.clearTimeout(state.errorAdvanceTimer);
                state.errorAdvanceTimer = null;
            }
        };

        const setStatus = (message) => {
            if (status) {
                status.textContent = message || '';
            }
        };

        const setTrackText = (track) => {
            if (title) {
                title.textContent = track?.title || player.dataset.noTracksLabel || 'No tracks available';
            }
            if (artist) {
                artist.textContent = track?.artist || player.dataset.localArtistLabel || '';
            }
            if (attribution) {
                setMusicAttribution(attribution, track);
            }
        };

        const updatePlayState = () => {
            const isPlaying = !audio.paused && !audio.ended;
            player.classList.toggle('is-playing', isPlaying);
            const label = isPlaying
                ? play.dataset.pauseLabel || 'Pause'
                : play.dataset.playLabel || 'Play';
            play.setAttribute('aria-label', label);
            play.title = label;
        };

        const updateProgress = () => {
            const total = Number.isFinite(audio.duration) ? audio.duration : 0;
            const position = Number.isFinite(audio.currentTime) ? audio.currentTime : 0;
            if (current) {
                current.textContent = formatMusicTime(position);
            }
            if (duration) {
                duration.textContent = formatMusicTime(total);
            }
            if (seek && !state.seeking) {
                seek.value = total > 0 ? String((position / total) * 100) : '0';
            }
        };

        const setTrack = (index, autoplay = false) => {
            cancelErrorAdvance();

            if (state.tracks.length === 0) {
                audio.removeAttribute('src');
                setTrackText(null);
                setStatus(player.dataset.noTracksLabel || 'No tracks available');
                updateProgress();
                updatePlayState();
                return;
            }

            state.index = normalizeTrackIndex(index, state.tracks.length);
            const track = state.tracks[state.index];
            audio.src = track.src;
            setTrackText(track);
            setStatus(`${state.index + 1} / ${state.tracks.length}`);
            updateProgress();

            if (autoplay) {
                playAudio(audio, player);
            }
        };

        const move = (direction, autoplay = true) => {
            if (state.tracks.length === 0) {
                return;
            }

            if (state.shuffle && state.tracks.length > 1) {
                let nextIndex = state.index;
                while (nextIndex === state.index) {
                    nextIndex = Math.floor(Math.random() * state.tracks.length);
                }
                setTrack(nextIndex, autoplay);
                return;
            }

            const nextIndex = state.index + direction;
            if (nextIndex >= state.tracks.length && !state.loop) {
                setTrack(state.tracks.length - 1, false);
                return;
            }
            if (nextIndex < 0 && !state.loop) {
                setTrack(0, false);
                return;
            }

            setTrack(nextIndex, autoplay);
        };

        const refreshServerPlaylist = async (preferredIndex = 0, autoplay = false) => {
            state.tracks = await loadMusicPlaylist(player.dataset.playlistUrl || '');
            const nextIndex = Math.min(Math.max(preferredIndex, 0), Math.max(state.tracks.length - 1, 0));
            setTrack(nextIndex, autoplay);
        };

        play.addEventListener('click', () => {
            if (!audio.src && state.tracks.length > 0) {
                setTrack(state.index, false);
            }

            if (audio.paused || audio.ended) {
                playAudio(audio, player);
            } else {
                audio.pause();
            }
        });

        previous?.addEventListener('click', () => move(-1));
        next?.addEventListener('click', () => move(1));
        shuffle?.addEventListener('click', () => {
            state.shuffle = !state.shuffle;
            shuffle.setAttribute('aria-pressed', String(state.shuffle));
        });
        loop?.addEventListener('click', () => {
            state.loop = !state.loop;
            loop.setAttribute('aria-pressed', String(state.loop));
        });

        seek?.addEventListener('input', () => {
            state.seeking = true;
        });
        seek?.addEventListener('change', () => {
            const total = Number.isFinite(audio.duration) ? audio.duration : 0;
            if (total > 0) {
                audio.currentTime = total * ((parseFloat(seek.value || '0') || 0) / 100);
            }
            state.seeking = false;
            updateProgress();
        });

        audio.addEventListener('play', updatePlayState);
        audio.addEventListener('pause', updatePlayState);
        audio.addEventListener('ended', () => {
            updatePlayState();
            move(1, true);
        });
        audio.addEventListener('loadedmetadata', updateProgress);
        audio.addEventListener('timeupdate', updateProgress);
        audio.addEventListener('error', () => {
            const failedSource = audio.currentSrc || audio.src;
            setStatus(player.dataset.errorLabel || 'Could not play track');
            updatePlayState();
            if (state.tracks.length <= 1) {
                return;
            }

            cancelErrorAdvance();

            const errorAdvanceToken = state.errorAdvanceToken;
            state.errorAdvanceTimer = window.setTimeout(() => {
                if (state.errorAdvanceToken !== errorAdvanceToken) {
                    return;
                }

                state.errorAdvanceTimer = null;
                const track = state.tracks[state.index];
                const currentSource = audio.currentSrc || audio.src;
                if (!track || track.src !== failedSource || currentSource !== failedSource) {
                    return;
                }

                if (state.index >= state.tracks.length - 1 && !state.loop) {
                    return;
                }

                move(1, true);
            }, 1500);
        });

        bindMusicPlayerAdmin(player, state, setTrack, refreshServerPlaylist, setStatus);

        files?.addEventListener('change', () => {
            const previousCount = state.tracks.length;
            addLocalMusicFiles(state, files.files, player);
            if (state.tracks.length > previousCount) {
                setTrack(previousCount, true);
            }
            files.value = '';
        });

        player.addEventListener('dragover', (event) => {
            if (!hasMusicTransfer(event.dataTransfer)) {
                return;
            }
            event.preventDefault();
            player.classList.add('is-dragover');
        });
        player.addEventListener('dragleave', () => {
            player.classList.remove('is-dragover');
        });
        player.addEventListener('drop', (event) => {
            if (!hasMusicTransfer(event.dataTransfer)) {
                return;
            }
            event.preventDefault();
            player.classList.remove('is-dragover');
            const previousCount = state.tracks.length;
            addLocalMusicFiles(state, event.dataTransfer?.files, player);
            if (state.tracks.length > previousCount) {
                setTrack(previousCount, true);
            }
        });

        setStatus(player.dataset.loadingLabel || 'Loading playlist');
        await refreshServerPlaylist(0, false);
        if (!adminOpen) {
            player.classList.add('dashboard-music-player--no-admin');
        }
    }

    // ---- Webamp mode for the dashboard music player -------------------------
    // The bundle is vendored under wwwroot/lib/webamp (see PROVENANCE.md there).
    // Loaded lazily exactly once, and only when a player runs in webamp mode, so
    // classic mode never pays the download.
    let webampLoaderPromise = null;
    function ensureWebampLoaded(src) {
        if (window.Webamp) {
            return Promise.resolve();
        }
        if (!webampLoaderPromise) {
            webampLoaderPromise = new Promise((resolve, reject) => {
                const script = document.createElement('script');
                script.src = src;
                script.async = true;
                script.onload = () => resolve();
                script.onerror = () => reject(new Error('webamp bundle failed to load'));
                document.head.appendChild(script);
            }).catch((error) => {
                webampLoaderPromise = null;   // a later widget may retry the load
                throw error;
            });
        }
        return webampLoaderPromise;
    }

    // webamp reports a skin it could not load with alert(). Leaving the page while the
    // skin is on its way cuts it off, and the dialog then blocks the page change. While a
    // player loads, these messages are counted instead of shown, and
    // initDashboardWebampPlayer falls back to the classic player. Every other dialog,
    // and every dialog once the players have loaded, is shown as usual.
    const webampSkinLoads = { active: 0, failures: 0, caught: false };
    function catchWebampSkinAlerts() {
        if (webampSkinLoads.caught) {
            return;
        }
        webampSkinLoads.caught = true;
        const showAlert = window.alert;
        window.alert = function (text) {
            if (webampSkinLoads.active > 0 && /^Failed to (download skin from |parse skin$)/.test(text)) {
                webampSkinLoads.failures += 1;
                return;
            }
            showAlert.apply(window, arguments);
        };
    }

    function toWebampTracks(tracks) {
        return tracks.map((track) => ({
            url: track.src,
            metaData: { artist: track.artist || '', title: track.title || '' }
        }));
    }

    // Window layout persistence. webamp only reads `windowLayout` at construction,
    // and its renderInto() ALWAYS dispatches centerWindowsInContainer, so the
    // group's absolute position inside the widget cannot be pinned - webamp
    // re-centers the whole stack on every mount. What we can (and do) persist is
    // everything else: which windows are open, shade mode, the playlist size and
    // the windows' arrangement relative to each other, which is what a user
    // actually arranges.
    // so we snapshot the live layout into localStorage and feed it back on init.
    // NOTE: a window OMITTED from windowLayout is closed by webamp, so every
    // window is always written out (see its setWindowLayout action creator).
    const WEBAMP_LAYOUT_PREFIX = 'omp.webamp.layout.';

    function webampLayoutKey(player) {
        // The picker's preview is not a widget: its layout is neither read nor kept.
        if (player.closest('[data-widget-preview]')) {
            return '';
        }
        const widget = player.closest('[data-dashboard-widget]');
        const id = widget?.dataset?.userActiveWidgetId || widget?.dataset?.widgetKey || '';
        return `${WEBAMP_LAYOUT_PREFIX}${id || 'default'}`;
    }

    function defaultWebampLayout() {
        // Stacked like a real Winamp: main on top, equalizer under it, playlist last.
        return {
            main: { position: { top: 0, left: 0 }, closed: false, shadeMode: false },
            equalizer: { position: { top: 116, left: 0 }, closed: false, shadeMode: false },
            playlist: {
                position: { top: 232, left: 0 }, closed: false, shadeMode: false,
                size: { extraWidth: 0, extraHeight: 0 }
            }
        };
    }

    function isFiniteNumber(value) {
        return typeof value === 'number' && Number.isFinite(value);
    }

    // Only shapes we can hand straight back to webamp are accepted; anything
    // partial or corrupt falls back to the default layout rather than throwing.
    function sanitizeWebampLayout(raw) {
        if (!raw || typeof raw !== 'object') {
            return null;
        }

        const clean = {};
        for (const id of ['main', 'equalizer', 'playlist']) {
            const w = raw[id];
            if (!w || typeof w !== 'object' || !w.position
                    || !isFiniteNumber(w.position.top) || !isFiniteNumber(w.position.left)) {
                return null;
            }

            clean[id] = {
                position: { top: w.position.top, left: w.position.left },
                closed: w.closed === true,
                shadeMode: w.shadeMode === true
            };
            if (id === 'playlist' && w.size
                    && isFiniteNumber(w.size.extraWidth) && isFiniteNumber(w.size.extraHeight)) {
                clean.playlist.size = { extraWidth: w.size.extraWidth, extraHeight: w.size.extraHeight };
            }
        }

        return clean;
    }

    function readWebampLayout(player) {
        try {
            const key = webampLayoutKey(player);
            if (!key) {
                return null;
            }
            const stored = window.localStorage.getItem(key);
            return sanitizeWebampLayout(JSON.parse(stored || 'null'));
        } catch {
            return null;   // private mode, blocked storage, corrupt value
        }
    }

    // `webamp.store` is public in the shipped types but marked "TODO: make
    // private", so every read is defensive: if a future bundle hides it we
    // simply stop persisting instead of breaking the player.
    function captureWebampLayout(webamp) {
        try {
            const windows = webamp?.store?.getState?.()?.windows?.genWindows;
            if (!windows) {
                return null;
            }

            const layout = {};
            for (const id of ['main', 'equalizer', 'playlist']) {
                const w = windows[id];
                if (!w || !w.position) {
                    return null;
                }

                layout[id] = {
                    position: { top: w.position.y, left: w.position.x },
                    closed: w.open === false,
                    shadeMode: w.shade === true
                };
                if (id === 'playlist' && Array.isArray(w.size)) {
                    // state keeps [extraWidth, extraHeight]; the option wants an object
                    layout.playlist.size = { extraWidth: w.size[0], extraHeight: w.size[1] };
                }
            }

            return layout;
        } catch {
            return null;
        }
    }

    // Returns true when webamp took over the player; false lets the caller fall
    // back to the classic audio-element player (missing bundle, unsupported
    // browser, render failure — the widget must keep playing music regardless).
    async function initDashboardWebampPlayer(player) {
        const mount = player.querySelector('[data-music-webamp]');
        const bundleSrc = player.dataset.webampSrc || '';
        if (!mount || !bundleSrc) {
            return false;
        }

        try {
            await ensureWebampLoaded(bundleSrc);
        } catch {
            return false;
        }

        const Webamp = window.Webamp;
        if (!Webamp || (typeof Webamp.browserIsSupported === 'function' && !Webamp.browserIsSupported())) {
            return false;
        }

        let skins = [];
        try {
            skins = JSON.parse(player.dataset.webampSkins || '[]');
        } catch {
            skins = [];
        }
        skins = skins.filter((skin) => skin && skin.url && skin.name);

        const status = player.querySelector('[data-music-status]');
        const setStatus = (message) => {
            if (status) {
                status.textContent = message || '';
            }
        };

        const widget = player.closest('[data-dashboard-widget]');
        const state = { tracks: [], index: 0 };
        state.tracks = await loadMusicPlaylist(player.dataset.playlistUrl);

        let webamp;
        catchWebampSkinAlerts();
        webampSkinLoads.active += 1;
        const failuresBefore = webampSkinLoads.failures;
        try {
            webamp = new Webamp({
                initialSkin: skins.length ? { url: skins[0].url } : undefined,
                availableSkins: skins,
                initialTracks: toWebampTracks(state.tracks),
                windowLayout: readWebampLayout(player) || defaultWebampLayout(),
                zIndex: 30
            });
            // webamp measures its parent at mount time to place and snap the
            // windows, so the mount must already have its FINAL size before
            // renderInto: both the webamp layout classes (which give the mount
            // its real box) and the reveal happen first. A display:none parent
            // measures 0x0 and the classic grid measures too small - either one
            // makes webamp shove the whole window stack inward.
            player.classList.add('dashboard-music-player--webamp');
            widget?.classList.add('dashboard-widget--webamp');
            mount.hidden = false;
            mount.classList.add('dashboard-music-player__webamp--loading');
            await webamp.renderInto(mount);
            const skinLoaded = await Promise.race([
                webamp.skinIsLoaded().then(() => true),
                new Promise((resolve) => setTimeout(() => resolve(false), 8000))
            ]);
            // webamp counts a failed skin as loaded and would show its built-in one.
            if (!skinLoaded || webampSkinLoads.failures !== failuresBefore) {
                try { webamp.dispose?.(); } catch { /* best effort */ }
                mount.hidden = true;
                mount.classList.remove('dashboard-music-player__webamp--loading');
                player.classList.remove('dashboard-music-player--webamp');
                widget?.classList.remove('dashboard-widget--webamp');
                return false;
            }
            mount.classList.remove('dashboard-music-player__webamp--loading');
        } catch {
            mount.hidden = true;
            mount.classList.remove('dashboard-music-player__webamp--loading');
            player.classList.remove('dashboard-music-player--webamp');
            widget?.classList.remove('dashboard-widget--webamp');
            return false;
        } finally {
            webampSkinLoads.active -= 1;
        }

        player.__ompWebamp = webamp;

        // Governance: the vendored bundle links to webamp.org from its About
        // menu. We do not ship links to pages we cannot answer for, so every
        // webamp.org anchor is rewritten to our repository the moment it
        // appears (menus render lazily). The bundle itself stays bit-identical
        // to the npm artifact - see PROVENANCE.md.
        const aboutUrl = player.dataset.webampAboutUrl || '';
        const aboutLabel = player.dataset.webampAboutLabel || '';
        if (aboutUrl) {
            const rewriteExternalLinks = (root) => {
                // href styrs alltid om; etiketten byts bara pa lankar som HAR
                // synlig text (kontextmenyn) - bitmapmenyns sprite-lank lamnas -
                // och bara nar den avviker, sa observern konvergerar aven nar
                // React ritar om menyn (ingen mutationsstorm).
                root.querySelectorAll('a[href*="webamp.org"]').forEach((anchor) => {
                    anchor.href = aboutUrl;
                    anchor.target = '_blank';
                    anchor.rel = 'noopener noreferrer';
                });
                if (aboutLabel) {
                    root.querySelectorAll(`a[href="${aboutUrl}"]`).forEach((anchor) => {
                        const text = anchor.textContent.trim();
                        if (text && text !== aboutLabel) {
                            anchor.textContent = aboutLabel;
                        }
                    });
                }
                // The baked-in default skin stays unreachable: drop the
                // "<Base Skin>" entry from the skins menu (exact leaf match,
                // so the Skins submenu itself is never touched).
                root.querySelectorAll('li').forEach((item) => {
                    if (item.textContent.trim() === '<Base Skin>') {
                        item.remove();
                    }
                });
            };
            rewriteExternalLinks(mount);
            const linkObserver = new MutationObserver(() => rewriteExternalLinks(mount));
            linkObserver.observe(mount, { childList: true, subtree: true });
            player.__ompWebampLinkObserver = linkObserver;

            // The right-click context menu is rendered through a React portal on
            // document.body (outside the mount), so it needs its own narrowly
            // scoped observer: only webamp's context-menu container is touched.
            const bodyObserver = new MutationObserver(() => {
                document.querySelectorAll('#webamp-context-menu').forEach(rewriteExternalLinks);
            });
            bodyObserver.observe(document.body, { childList: true, subtree: true });
            player.__ompWebampBodyObserver = bodyObserver;
        }

        const scaleWebampMount = () => {
            const width = player.clientWidth;
            const scale = width > 0 ? Math.min(1, width / 275) : 1;
            mount.style.transformOrigin = 'top left';
            mount.style.transform = scale < 1 ? `scale(${scale})` : '';
        };
        scaleWebampMount();
        if (typeof ResizeObserver === 'function') {
            const observer = new ResizeObserver(scaleWebampMount);
            observer.observe(player);
            player.__ompWebampResizeObserver = observer;
        }

        setStatus(state.tracks.length === 0 ? (player.dataset.noTracksLabel || '') : '');

        // Persist the layout whenever it changes. The store also ticks on every
        // playback frame, so writes are debounced AND compared - localStorage is
        // only touched when the layout itself actually differs.
        const layoutStorageKey = webampLayoutKey(player);
        if (layoutStorageKey && typeof webamp.__onStateChange === 'function') {
            let lastSerialized = JSON.stringify(captureWebampLayout(webamp));
            let saveTimer = null;
            const unsubscribe = webamp.__onStateChange(() => {
                if (saveTimer !== null) {
                    return;
                }

                saveTimer = setTimeout(() => {
                    saveTimer = null;
                    const serialized = JSON.stringify(captureWebampLayout(webamp));
                    if (!serialized || serialized === 'null' || serialized === lastSerialized) {
                        return;
                    }

                    lastSerialized = serialized;
                    try {
                        window.localStorage.setItem(layoutStorageKey, serialized);
                    } catch { /* storage blocked or full - layout just stops persisting */ }
                }, 400);
            });
            player.__ompWebampLayoutUnsubscribe = () => {
                if (saveTimer !== null) {
                    clearTimeout(saveTimer);
                    saveTimer = null;
                }
                try { unsubscribe(); } catch { /* best effort */ }
            };
        }

        const refreshServerPlaylist = async (preferredIndex = 0) => {
            state.tracks = await loadMusicPlaylist(player.dataset.playlistUrl);
            webamp.setTracksToPlay(toWebampTracks(state.tracks));
            const clamped = Math.min(Math.max(0, preferredIndex), Math.max(0, state.tracks.length - 1));
            state.index = clamped;
            if (state.tracks.length > 0 && typeof webamp.setCurrentTrack === 'function') {
                webamp.setCurrentTrack(clamped);
            }
            setStatus(state.tracks.length === 0 ? (player.dataset.noTracksLabel || '') : '');
        };
        const setTrack = (index) => {
            state.index = index;
            if (typeof webamp.setCurrentTrack === 'function') {
                webamp.setCurrentTrack(index);
            }
        };

        bindMusicPlayerAdmin(player, state, setTrack, refreshServerPlaylist, setStatus);
        return true;
    }

    async function playAudio(audio, player) {
        try {
            await audio.play();
        } catch {
            const status = player.querySelector('[data-music-status]');
            if (status) {
                status.textContent = player.dataset.errorLabel || 'Could not play track';
            }
        }
    }

    async function loadMusicPlaylist(playlistUrl) {
        if (!playlistUrl) {
            return [];
        }

        try {
            const response = await fetch(playlistUrl, { credentials: 'same-origin' });
            if (!response.ok) {
                return [];
            }

            const json = await response.json();
            const baseUrl = new URL(response.url || playlistUrl, document.baseURI);
            return Array.isArray(json.tracks)
                ? json.tracks.map((track) => normalizePlaylistTrack(track, baseUrl)).filter(Boolean)
                : [];
        } catch {
            return [];
        }
    }

    function normalizePlaylistTrack(track, baseUrl) {
        if (!track || typeof track !== 'object') {
            return null;
        }

        const rawSource = String(track.src || track.url || '').trim();
        if (!rawSource) {
            return null;
        }

        let source;
        try {
            source = new URL(rawSource, baseUrl).toString();
        } catch {
            return null;
        }

        return {
            src: source,
            title: String(track.title || getFileStem(rawSource) || 'Track').trim(),
            artist: String(track.artist || '').trim(),
            attribution: String(track.attribution || '').trim(),
            source: String(track.source || track.sourceUrl || '').trim(),
            description: String(track.description || '').trim()
        };
    }

    function addLocalMusicFiles(state, fileList, player) {
        const files = Array.from(fileList || [])
            .filter(isMusicFile);
        files.forEach((file) => {
            const source = URL.createObjectURL(file);
            registerMusicObjectUrl(player, source);
            state.tracks.push({
                src: source,
                title: getFileStem(file.name) || file.name,
                artist: player.dataset.localArtistLabel || 'Local file',
                attribution: '',
                source: '',
                description: ''
            });
        });
    }

    function bindMusicPlayerAdmin(player, state, setTrack, refreshServerPlaylist, setStatus) {
        const open = player.querySelector('[data-music-admin-open]');
        const panel = player.querySelector('[data-music-admin-panel]');
        const close = player.querySelector('[data-music-admin-close]');
        const upload = player.querySelector('[data-music-admin-upload]');
        const zipUpload = player.querySelector('[data-music-admin-zip-upload]');
        const zip = player.querySelector('[data-music-admin-zip]');
        const file = player.querySelector('[data-music-admin-file]');
        if (!open || !panel) {
            return;
        }

        player.__ompMusicAdminPanel = panel;
        if (!panel.id) {
            dashboardWidgetPopupId += 1;
            panel.id = `dashboard-music-admin-${dashboardWidgetPopupId}`;
        }
        open.setAttribute('aria-controls', panel.id);
        open.setAttribute('aria-expanded', 'false');

        const isPanelOpen = () => window.ompDashboardWidgetPopups?.isOpenFor?.(panel) || !panel.hidden;
        const closePanel = (restoreFocus = false) => {
            if (window.ompDashboardWidgetPopups?.isOpenFor?.(panel)) {
                window.ompDashboardWidgetPopups.close({ restoreFocus });
                return;
            }

            panel.hidden = true;
            open.setAttribute('aria-expanded', 'false');
            if (restoreFocus && open.isConnected) {
                open.focus({ preventScroll: true });
            }
        };
        const openPanel = () => {
            const opened = window.ompDashboardWidgetPopups?.open?.({
                anchor: open,
                content: panel,
                ownerWidget: player.closest('[data-dashboard-widget]'),
                ownerWidgetId: player.closest('[data-dashboard-widget]')?.dataset?.userActiveWidgetId || '',
                placement: 'bottom-end',
                onClose: () => {
                    panel.hidden = true;
                    open.setAttribute('aria-expanded', 'false');
                }
            });

            if (!opened) {
                panel.hidden = false;
                open.setAttribute('aria-expanded', 'true');
            }
        };

        bindMusicAdminTabs(panel);
        open.addEventListener('click', (event) => {
            event.preventDefault();
            if (isPanelOpen()) {
                closePanel(false);
                return;
            }

            openPanel();
        });
        close?.addEventListener('click', (event) => {
            event.preventDefault();
            closePanel(true);
        });

        upload?.addEventListener('click', async () => {
            const selectedFile = file?.files?.[0] || null;
            if (!isMusicFile(selectedFile)) {
                setStatus(player.dataset.selectMp3Label || 'Select an MP3 file.');
                return;
            }

            if (isMusicUploadTooLarge(player, selectedFile)) {
                setStatus(player.dataset.uploadTooLargeLabel || 'The selected file is too large for this upload surface.');
                return;
            }

            const formData = new FormData();
            formData.append('file', selectedFile);
            appendMusicAdminField(formData, player, 'title');
            appendMusicAdminField(formData, player, 'artist');
            appendMusicAdminField(formData, player, 'attribution');
            appendMusicAdminField(formData, player, 'source');
            appendMusicAdminField(formData, player, 'description');

            await submitMusicAdminForm(player, player.dataset.uploadUrl, formData, async () => {
                const previousCount = state.tracks.length;
                await refreshServerPlaylist(previousCount, false);
                clearMusicAdminTrackFields(player);
            }, setStatus, [upload]);
        });

        zipUpload?.addEventListener('click', async () => {
            const selectedZip = zip.files?.[0] || null;
            if (!selectedZip) {
                setStatus(player.dataset.selectZipLabel || 'Select a ZIP package.');
                return;
            }

            if (isMusicUploadTooLarge(player, selectedZip)) {
                setStatus(player.dataset.uploadTooLargeLabel || 'The selected file is too large for this upload surface.');
                return;
            }

            const formData = new FormData();
            formData.append('zipFile', selectedZip);
            await submitMusicAdminForm(player, player.dataset.zipUploadUrl, formData, async () => {
                await refreshServerPlaylist(state.index, false);
                zip.value = '';
                if (state.tracks.length > 0) {
                    setTrack(state.index, false);
                }
            }, setStatus, [zipUpload]);
        });
    }

    function bindMusicAdminTabs(panel) {
        const tabs = Array.from(panel.querySelectorAll('[data-music-admin-tab]'));
        const panes = Array.from(panel.querySelectorAll('[data-music-admin-pane]'));
        tabs.forEach((tab) => {
            tab.addEventListener('click', () => {
                const mode = tab.dataset.musicAdminTab || 'mp3';
                tabs.forEach((candidate) => {
                    const selected = candidate === tab;
                    candidate.classList.toggle('is-active', selected);
                    candidate.setAttribute('aria-selected', selected ? 'true' : 'false');
                });
                panes.forEach((pane) => {
                    pane.hidden = pane.dataset.musicAdminPane !== mode;
                });
            });
        });
    }

    function isMusicUploadTooLarge(player, file) {
        const maxBytes = parsePositiveInteger(player.dataset.maxUploadBytes, 0);
        return maxBytes > 0 && !!file && file.size > maxBytes;
    }

    function appendMusicAdminField(formData, player, field) {
        const input = getMusicAdminInput(player, field);
        formData.append(field, input?.value || '');
    }

    async function submitMusicAdminForm(player, url, formData, onSuccess, setStatus, busyControls = []) {
        const root = player.closest('[data-dashboard-root]');
        const token = root?.querySelector('[data-dashboard-token-form] input[name="__RequestVerificationToken"]')?.value || '';
        busyControls.forEach((control) => {
            if (control) {
                control.disabled = true;
            }
        });
        setStatus(player.dataset.uploadingLabel || 'Uploading music...');
        try {
            await postFormData(url, token, formData);
            setStatus(player.dataset.uploadSuccessLabel || 'Music library updated.');
            await onSuccess();
        } catch (error) {
            const message = error?.status === 413
                ? player.dataset.uploadTooLargeLabel || 'The selected file is too large for this upload surface.'
                : error?.message || player.dataset.uploadErrorLabel || 'Could not update music library.';
            setStatus(message);
        } finally {
            busyControls.forEach((control) => {
                if (control) {
                    control.disabled = false;
                }
            });
        }
    }

    function clearMusicAdminTrackFields(player) {
        ['file', 'title', 'artist', 'attribution', 'source', 'description'].forEach((field) => {
            const input = getMusicAdminInput(player, field);
            if (input) {
                input.value = '';
            }
        });
    }

    function getMusicAdminInput(player, field) {
        return player.__ompMusicAdminPanel?.querySelector(`[data-music-admin-${field}]`)
            || player.querySelector(`[data-music-admin-${field}]`);
    }

    async function loadBlankWidgetImages(root, force = false) {
        if (!force && Array.isArray(blankWidgetImagesCache)) {
            return blankWidgetImagesCache;
        }

        const url = root?.dataset?.blankWidgetImagesUrl || '';
        if (!url) {
            blankWidgetImagesCache = [];
            return blankWidgetImagesCache;
        }

        try {
            const response = await fetch(url, { credentials: 'same-origin' });
            if (!response.ok) {
                blankWidgetImagesCache = [];
                return blankWidgetImagesCache;
            }

            const payload = await response.json();
            blankWidgetImagesCache = Array.isArray(payload?.images)
                ? payload.images.map(normalizeBlankWidgetImage).filter(Boolean)
                : [];
            return blankWidgetImagesCache;
        } catch {
            blankWidgetImagesCache = [];
            return blankWidgetImagesCache;
        }
    }

    function normalizeBlankWidgetImage(image) {
        const id = normalizeBlankWidgetImageId(image?.id ?? image?.binaryDataId);
        if (id <= 0) {
            return null;
        }

        return {
            id,
            displayName: String(image.displayName || image.fileName || `Image ${id}`).trim(),
            src: String(image.src || image.url || '').trim(),
            fileName: String(image.fileName || '').trim(),
            contentType: String(image.contentType || '').trim(),
            contentHash: String(image.contentHash || image.binaryDataHash || '').trim()
        };
    }

    function bindBlankWidgetRuntimeControls(root, canvas, widget, token, state) {
        if (!isBlankWidgetPayload(widget.dataset.widgetPayload)) {
            return;
        }

        ensureBlankWidgetRuntimeMarkup(root, widget);
        const blank = widget.querySelector('[data-blank-widget]');
        if (!blank || blank.dataset.blankWidgetRuntimeBound === 'true') {
            return;
        }

        blank.dataset.blankWidgetRuntimeBound = 'true';
        const previous = blank.querySelector('[data-blank-widget-previous]');
        const next = blank.querySelector('[data-blank-widget-next]');
        const localFile = blank.querySelector('[data-blank-widget-local-file]');

        previous?.addEventListener('click', async (event) => {
            event.preventDefault();
            event.stopPropagation();
            await moveBlankWidgetChoice(root, canvas, widget, token, state, -1);
        });

        next?.addEventListener('click', async (event) => {
            event.preventDefault();
            event.stopPropagation();
            await moveBlankWidgetChoice(root, canvas, widget, token, state, 1);
        });

        localFile?.addEventListener('change', () => {
            const choices = addLocalBlankWidgetImages(root, widget, localFile.files);
            if (choices.length > 0) {
                selectBlankWidgetChoice(root, canvas, widget, token, state, choices[0], false);
            }

            localFile.value = '';
        });

        blank.addEventListener('dragover', (event) => {
            if (!hasBlankWidgetImageTransfer(event.dataTransfer)) {
                return;
            }

            event.preventDefault();
            blank.classList.add('is-dragover');
        });

        blank.addEventListener('dragleave', () => {
            blank.classList.remove('is-dragover');
        });

        blank.addEventListener('drop', (event) => {
            if (!hasBlankWidgetImageTransfer(event.dataTransfer)) {
                return;
            }

            event.preventDefault();
            blank.classList.remove('is-dragover');
            const choices = addLocalBlankWidgetImages(root, widget, event.dataTransfer?.files);
            if (choices.length > 0) {
                selectBlankWidgetChoice(root, canvas, widget, token, state, choices[0], false);
            }
        });

        bindBlankWidgetAdmin(root, widget, () => {});
        refreshBlankWidgetImageOptions(root).catch(() => {});
    }

    function ensureBlankWidgetRuntimeMarkup(root, widget) {
        const blank = widget.querySelector('[data-blank-widget]');
        if (!blank) {
            return;
        }

        let media = blank.querySelector('[data-blank-widget-media]');
        if (!media) {
            media = document.createElement('div');
            media.className = 'dashboard-widget__blank-media';
            media.dataset.blankWidgetMedia = '';
            const existingChildren = Array.from(blank.childNodes);
            existingChildren.forEach((child) => {
                if (child.nodeType === Node.ELEMENT_NODE
                    && child.matches?.('[data-blank-widget-controls], [data-blank-widget-admin]')) {
                    return;
                }

                media.appendChild(child);
            });
            blank.prepend(media);
        }

        if (!blank.querySelector('[data-blank-widget-controls]') && root.dataset.canEdit === 'true') {
            const controls = document.createElement('div');
            controls.className = 'dashboard-widget__blank-controls';
            controls.dataset.blankWidgetControls = '';
            controls.appendChild(createBlankWidgetControlButton(root.dataset.blankWidgetPreviousLabel || 'Previous image', 'previous'));
            controls.appendChild(createBlankWidgetControlButton(root.dataset.blankWidgetNextLabel || 'Next image', 'next'));

            const local = document.createElement('label');
            local.className = 'dashboard-widget__blank-button dashboard-widget__blank-local';
            local.title = root.dataset.blankWidgetAddLocalLabel || 'Add local image';
            local.setAttribute('aria-label', root.dataset.blankWidgetAddLocalLabel || 'Add local image');
            const input = document.createElement('input');
            input.type = 'file';
            input.accept = 'image/gif,image/png,image/jpeg,.gif,.png,.jpg,.jpeg';
            input.dataset.blankWidgetLocalFile = '';
            const icon = document.createElement('span');
            icon.className = 'dashboard-widget__blank-icon dashboard-widget__blank-icon--add';
            icon.setAttribute('aria-hidden', 'true');
            local.append(input, icon);
            controls.appendChild(local);

            if (root.dataset.isPortalAdmin === 'true') {
                controls.appendChild(createBlankWidgetControlButton(root.dataset.blankWidgetManageLibraryLabel || 'Manage image library', 'library'));
            }

            blank.appendChild(controls);
        }

        if (root.dataset.isPortalAdmin === 'true' && !blank.querySelector('[data-blank-widget-admin]')) {
            blank.appendChild(createBlankWidgetAdminControls(root));
        }
    }

    function createBlankWidgetControlButton(label, kind) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'dashboard-widget__blank-button';
        button.title = label;
        button.setAttribute('aria-label', label);
        if (kind === 'previous') {
            button.dataset.blankWidgetPrevious = '';
        } else if (kind === 'next') {
            button.dataset.blankWidgetNext = '';
        } else if (kind === 'library') {
            button.dataset.blankWidgetAdminOpen = '';
        }

        const icon = document.createElement('span');
        icon.className = `dashboard-widget__blank-icon dashboard-widget__blank-icon--${kind}`;
        icon.setAttribute('aria-hidden', 'true');
        button.appendChild(icon);
        return button;
    }

    async function moveBlankWidgetChoice(root, canvas, widget, token, state, direction) {
        const choices = await getBlankWidgetChoices(root, widget);
        if (choices.length === 0) {
            return;
        }

        const currentValue = getCurrentBlankWidgetChoiceValue(widget);
        const currentIndex = Math.max(0, choices.findIndex((choice) => choice.value === currentValue));
        const nextIndex = normalizeTrackIndex(currentIndex + direction, choices.length);
        await selectBlankWidgetChoice(root, canvas, widget, token, state, choices[nextIndex], true);
    }

    async function getBlankWidgetChoices(root, widget) {
        const images = await loadBlankWidgetImages(root);
        const choices = [
            {
                kind: 'static',
                value: 'static:0',
                label: root.dataset.blankWidgetDefaultLabel || 'Default',
                variant: 0,
                src: ''
            },
            {
                kind: 'static',
                value: 'static:1',
                label: root.dataset.blankWidgetOneLabel || 'Variant 1',
                variant: 1,
                src: '/img/blank-widget/1.gif'
            },
            {
                kind: 'static',
                value: 'static:2',
                label: root.dataset.blankWidgetTwoLabel || 'Variant 2',
                variant: 2,
                src: '/img/blank-widget/2.gif'
            }
        ];

        images.forEach((image) => {
            choices.push({
                kind: 'server',
                value: `image:${image.id}`,
                label: image.displayName || `Image ${image.id}`,
                imageId: image.id,
                src: image.src
            });
        });

        getBlankWidgetLocalImages(widget).forEach((image) => choices.push(image));
        return choices;
    }

    function getCurrentBlankWidgetChoiceValue(widget) {
        const selectedLocal = widget.__ompBlankWidgetSelectedLocalValue || '';
        return selectedLocal || getBlankWidgetStyleValue(widget);
    }

    async function selectBlankWidgetChoice(root, canvas, widget, token, state, choice, persistServerChoice) {
        if (!choice) {
            return;
        }

        if (choice.kind === 'local') {
            widget.__ompBlankWidgetSelectedLocalValue = choice.value;
            widget.__ompBlankWidgetSelectedLocalUrl = choice.src;
            widget.dataset.widgetStringData = '';
            widget.dataset.widgetIntData = '';
            renderBlankWidgetVariant(widget, 0, 0);
            return;
        }

        widget.__ompBlankWidgetSelectedLocalValue = '';
        widget.__ompBlankWidgetSelectedLocalUrl = '';
        applyBlankWidgetStyleValue(widget, choice.value);
        applyWidgetSettings(widget);
        if (persistServerChoice) {
            await persistDashboardWidgetSelection(root, canvas, token, state);
        }
    }

    async function persistDashboardWidgetSelection(root, canvas, token, state) {
        if (!root || !canvas || !state || root.dataset.canEdit !== 'true') {
            return;
        }

        try {
            await saveDashboardChanges(root, canvas, token, state);
        } catch (error) {
            handleDashboardSaveError(root, error);
        }
    }

    function addLocalBlankWidgetImages(root, widget, fileList) {
        const images = getBlankWidgetLocalImages(widget);
        const added = [];
        Array.from(fileList || []).filter(isBlankWidgetImageFile).forEach((file) => {
            const source = URL.createObjectURL(file);
            registerBlankWidgetObjectUrl(widget, source);
            const choice = {
                kind: 'local',
                value: `local:${Date.now().toString(36)}:${images.length}`,
                label: getFileStem(file.name) || root.dataset.blankWidgetLocalLabel || 'Local image',
                src: source
            };
            images.push(choice);
            added.push(choice);
        });

        return added;
    }

    function getBlankWidgetLocalImages(widget) {
        if (!widget.__ompBlankWidgetLocalImages) {
            Object.defineProperty(widget, '__ompBlankWidgetLocalImages', {
                value: [],
                configurable: true
            });
        }

        return widget.__ompBlankWidgetLocalImages;
    }

    function hasBlankWidgetImageTransfer(dataTransfer) {
        return Array.from(dataTransfer?.items || []).some((item) => {
            const file = typeof item.getAsFile === 'function' ? item.getAsFile() : null;
            return item.type?.startsWith('image/') || isBlankWidgetImageFile(file);
        }) || Array.from(dataTransfer?.files || []).some(isBlankWidgetImageFile);
    }

    async function refreshBlankWidgetImageOptions(root, selectedWidget = null, selectedValue = '') {
        const images = await loadBlankWidgetImages(root);
        root.querySelectorAll('[data-blank-widget-style-control]').forEach((select) => {
            const widget = select.closest('[data-dashboard-widget]');
            const desired = selectedWidget && widget === selectedWidget
                ? selectedValue
                : getBlankWidgetStyleValue(widget);
            updateBlankWidgetStyleOptions(root, select, images, desired);
        });
    }

    function updateBlankWidgetStyleOptions(root, select, images, selectedValue) {
        const selected = String(selectedValue || 'static:0');
        select.replaceChildren(
            createBlankWidgetOption('static:0', root.dataset.blankWidgetDefaultLabel || 'Default'),
            createBlankWidgetOption('static:1', root.dataset.blankWidgetOneLabel || 'Variant 1'),
            createBlankWidgetOption('static:2', root.dataset.blankWidgetTwoLabel || 'Variant 2'));

        const group = document.createElement('optgroup');
        group.label = root.dataset.blankWidgetCustomLabel || 'Custom image';
        group.dataset.blankWidgetCustomGroup = '';
        if (images.length === 0) {
            const empty = createBlankWidgetOption('', root.dataset.blankWidgetNoCustomImagesLabel || 'No custom images');
            empty.disabled = true;
            group.appendChild(empty);
        } else {
            images.forEach((image) => {
                group.appendChild(createBlankWidgetOption(`image:${image.id}`, image.displayName || `Image ${image.id}`));
            });
        }
        select.appendChild(group);

        if (selected.startsWith('image:')
            && !Array.from(select.options).some((option) => option.value === selected)) {
            const fallback = createBlankWidgetOption(selected, `${root.dataset.blankWidgetCustomLabel || 'Custom image'} ${selected.slice('image:'.length)}`);
            group.appendChild(fallback);
        }

        select.value = Array.from(select.options).some((option) => option.value === selected)
            ? selected
            : 'static:0';
    }

    function createBlankWidgetOption(value, label) {
        const option = document.createElement('option');
        option.value = value;
        option.textContent = label;
        return option;
    }

    function bindBlankWidgetAdmin(root, widget, onChange) {
        const panel = widget.querySelector('[data-blank-widget-admin]');
        if (!panel || panel.dataset.blankWidgetAdminBound === 'true') {
            return;
        }

        panel.dataset.blankWidgetAdminBound = 'true';
        const blank = widget.querySelector('[data-blank-widget]');
        const open = blank?.querySelector('[data-blank-widget-admin-open]');
        const close = panel.querySelector('[data-blank-widget-admin-close]');
        const file = panel.querySelector('[data-blank-widget-file]');
        const displayName = panel.querySelector('[data-blank-widget-display-name]');
        const upload = panel.querySelector('[data-blank-widget-upload]');
        const zip = panel.querySelector('[data-blank-widget-zip]');
        const zipUpload = panel.querySelector('[data-blank-widget-zip-upload]');
        const status = panel.querySelector('[data-blank-widget-status]');

        bindBlankWidgetAdminTabs(panel);
        open?.addEventListener('click', (event) => {
            event.preventDefault();
            event.stopPropagation();
            panel.hidden = !panel.hidden;
            open.setAttribute('aria-expanded', String(!panel.hidden));
        });
        close?.addEventListener('click', (event) => {
            event.preventDefault();
            event.stopPropagation();
            panel.hidden = true;
            open?.setAttribute('aria-expanded', 'false');
        });

        upload?.addEventListener('click', async () => {
            const selectedFile = file?.files?.[0] || null;
            if (!isBlankWidgetImageFile(selectedFile)) {
                setBlankWidgetStatus(status, root.dataset.blankWidgetSelectImageLabel || 'Select an image or GIF file.');
                return;
            }

            if (isBlankWidgetUploadTooLarge(root, selectedFile, 'blankWidgetMaxImageBytes')) {
                setBlankWidgetStatus(status, root.dataset.blankWidgetUploadTooLargeLabel || 'The selected image is too large.');
                return;
            }

            const formData = new FormData();
            formData.append('file', selectedFile);
            formData.append('displayName', displayName?.value || '');
            await submitBlankWidgetAdminForm(
                root,
                root.dataset.uploadBlankWidgetImageUrl,
                formData,
                [upload],
                status,
                async (result) => {
                    await applyBlankWidgetUploadResult(root, widget, result, onChange, false);
                    if (file) {
                        file.value = '';
                    }
                    if (displayName) {
                        displayName.value = '';
                    }
                });
        });

        zipUpload?.addEventListener('click', async () => {
            const selectedZip = zip.files?.[0] || null;
            if (!selectedZip) {
                setBlankWidgetStatus(status, root.dataset.blankWidgetSelectZipLabel || 'Select a ZIP package.');
                return;
            }

            if (isBlankWidgetUploadTooLarge(root, selectedZip, 'blankWidgetMaxZipBytes')) {
                setBlankWidgetStatus(status, root.dataset.blankWidgetUploadTooLargeLabel || 'The selected image is too large.');
                return;
            }

            const formData = new FormData();
            formData.append('zipFile', selectedZip);
            await submitBlankWidgetAdminForm(
                root,
                root.dataset.uploadBlankWidgetImagesZipUrl,
                formData,
                [zipUpload],
                status,
                async (result) => {
                    await applyBlankWidgetUploadResult(root, widget, result, onChange, false);
                    zip.value = '';
                });
        });
    }

    function bindBlankWidgetAdminTabs(panel) {
        const tabs = Array.from(panel.querySelectorAll('[data-blank-widget-admin-tab]'));
        const panes = Array.from(panel.querySelectorAll('[data-blank-widget-admin-pane]'));
        function selectTab(tab, moveFocus = true) {
            const mode = tab.dataset.blankWidgetAdminTab || 'image';
            tabs.forEach((candidate) => {
                const selected = candidate === tab;
                candidate.classList.toggle('is-active', selected);
                candidate.setAttribute('aria-selected', selected ? 'true' : 'false');
                candidate.tabIndex = selected ? 0 : -1;
            });
            panes.forEach((pane) => {
                pane.hidden = pane.dataset.blankWidgetAdminPane !== mode;
            });
            if (moveFocus) {
                tab.focus();
            }
        }

        tabs.forEach((tab, index) => {
            tab.addEventListener('click', () => selectTab(tab));
            tab.addEventListener('keydown', (event) => {
                let nextIndex;
                switch (event.key) {
                    case 'ArrowRight': nextIndex = (index + 1) % tabs.length; break;
                    case 'ArrowLeft': nextIndex = (index + tabs.length - 1) % tabs.length; break;
                    case 'Home': nextIndex = 0; break;
                    case 'End': nextIndex = tabs.length - 1; break;
                    default: return;
                }
                event.preventDefault();
                selectTab(tabs[nextIndex]);
            });
        });
        const initialTab = tabs.find(tab => tab.getAttribute('aria-selected') === 'true') || tabs[0];
        if (initialTab) {
            selectTab(initialTab, false);
        }
    }

    function isBlankWidgetImageFile(file) {
        if (!file) {
            return false;
        }

        const name = String(file.name || '').toLowerCase();
        return file.type === 'image/gif'
            || file.type === 'image/png'
            || file.type === 'image/jpeg'
            || name.endsWith('.gif')
            || name.endsWith('.png')
            || name.endsWith('.jpg')
            || name.endsWith('.jpeg');
    }

    function isBlankWidgetUploadTooLarge(root, file, dataKey) {
        const maxBytes = parsePositiveInteger(root?.dataset?.[dataKey], 0);
        return maxBytes > 0 && !!file && file.size > maxBytes;
    }

    async function submitBlankWidgetAdminForm(root, url, formData, busyControls, status, onSuccess) {
        const token = root.querySelector('[data-dashboard-token-form] input[name="__RequestVerificationToken"]')?.value || '';
        busyControls.forEach((control) => {
            if (control) {
                control.disabled = true;
            }
        });
        setBlankWidgetStatus(status, root.dataset.blankWidgetUploadingLabel || 'Uploading image...');

        try {
            const result = await postFormData(url, token, formData);
            setBlankWidgetStatus(status, root.dataset.blankWidgetUploadSuccessLabel || 'Blank widget image library updated.');
            await onSuccess(result);
        } catch (error) {
            const message = error?.status === 413
                ? root.dataset.blankWidgetUploadTooLargeLabel || 'The selected image is too large.'
                : error?.message || root.dataset.blankWidgetUploadErrorLabel || 'Could not update blank widget image library.';
            setBlankWidgetStatus(status, message);
        } finally {
            busyControls.forEach((control) => {
                if (control) {
                    control.disabled = false;
                }
            });
        }
    }

    async function applyBlankWidgetUploadResult(root, widget, result, onChange, selectUploadedImage = false) {
        if (Array.isArray(result?.images)) {
            blankWidgetImagesCache = result.images.map(normalizeBlankWidgetImage).filter(Boolean);
        } else {
            blankWidgetImagesCache = null;
        }

        const selectedImageId = normalizeBlankWidgetImageId(result?.selectedImageId ?? result?.SelectedImageId);
        const selectedValue = selectedImageId > 0 ? `image:${selectedImageId}` : getBlankWidgetStyleValue(widget);
        await refreshBlankWidgetImageOptions(root, widget, selectedValue);
        if (selectUploadedImage && selectedImageId > 0) {
            applyBlankWidgetStyleValue(widget, selectedValue);
            applyWidgetSettings(widget);
            onChange();
        }
    }

    function setBlankWidgetStatus(status, message) {
        if (status) {
            status.textContent = message || '';
        }
    }

    function setMusicAttribution(container, track) {
        container.replaceChildren();
        if (!track) {
            return;
        }

        const text = [track.attribution, track.description].filter(Boolean).join(' - ');
        if (text) {
            container.appendChild(document.createTextNode(text));
        }

        // track.src and track.url are normalized through new URL(...) when the playlist is
        // parsed; track.source was the one field that reached an href raw (R8-P1-7). A playlist
        // is operator-supplied JSON, so a javascript: source landed straight in this anchor.
        const trackSourceHref = toHttpSourceHref(track.source);
        if (trackSourceHref) {
            if (container.childNodes.length > 0) {
                container.appendChild(document.createTextNode(' - '));
            }

            const link = document.createElement('a');
            link.href = trackSourceHref;
            link.target = '_blank';
            link.rel = 'noopener noreferrer';
            link.textContent = getMusicSourceLabel(track.source);
            container.appendChild(link);
        }
    }

    function registerMusicObjectUrl(player, source) {
        const playerUrls = getMusicPlayerObjectUrls(player);
        playerUrls.add(source);
        musicObjectUrls.add(source);
    }

    function getMusicPlayerObjectUrls(player) {
        if (!player.__ompMusicObjectUrls) {
            Object.defineProperty(player, '__ompMusicObjectUrls', {
                value: new Set(),
                configurable: true
            });
        }

        return player.__ompMusicObjectUrls;
    }

    function revokeDashboardMusicPlayerObjectUrls(scope) {
        getDashboardMusicPlayers(scope).forEach((player) => {
            const playerUrls = player.__ompMusicObjectUrls;
            if (!playerUrls) {
                return;
            }

            playerUrls.forEach(revokeMusicObjectUrl);
            playerUrls.clear();
        });
    }

    function revokeMusicObjectUrl(source) {
        URL.revokeObjectURL(source);
        musicObjectUrls.delete(source);
    }

    function registerBlankWidgetObjectUrl(widget, source) {
        const widgetUrls = getBlankWidgetObjectUrls(widget);
        widgetUrls.add(source);
        blankImageObjectUrls.add(source);
    }

    function getBlankWidgetObjectUrls(widget) {
        if (!widget.__ompBlankWidgetObjectUrls) {
            Object.defineProperty(widget, '__ompBlankWidgetObjectUrls', {
                value: new Set(),
                configurable: true
            });
        }

        return widget.__ompBlankWidgetObjectUrls;
    }

    function revokeBlankWidgetObjectUrls(widget) {
        const widgetUrls = widget.__ompBlankWidgetObjectUrls;
        if (!widgetUrls) {
            return;
        }

        widgetUrls.forEach((source) => {
            URL.revokeObjectURL(source);
            blankImageObjectUrls.delete(source);
        });
        widgetUrls.clear();
    }

    /// Resolves a track's "source" link to an absolute http(s) URL, or null when it is anything
    /// else. Scheme allowlisting is the check that matters here: new URL() happily parses
    /// javascript: and data: URLs (R8-P1-7).
    function toHttpSourceHref(source) {
        if (typeof source !== 'string' || source.trim().length === 0) {
            return null;
        }

        try {
            const resolved = new URL(source.trim(), document.baseURI);
            return resolved.protocol === 'http:' || resolved.protocol === 'https:'
                ? resolved.toString()
                : null;
        } catch {
            return null;
        }
    }

    function getMusicSourceLabel(source) {
        try {
            return new URL(source, document.baseURI).hostname || source;
        } catch {
            return source;
        }
    }

    function hasMusicTransfer(dataTransfer) {
        return Array.from(dataTransfer?.items || []).some((item) => {
            const file = typeof item.getAsFile === 'function' ? item.getAsFile() : null;
            return item.type === 'audio/mpeg' || isMusicFile(file);
        }) || Array.from(dataTransfer?.files || []).some(isMusicFile);
    }

    function isMusicFile(file) {
        return !!file && (file.type === 'audio/mpeg' || file.name.toLowerCase().endsWith('.mp3'));
    }

    function normalizeTrackIndex(index, count) {
        if (count <= 0) {
            return 0;
        }

        return ((index % count) + count) % count;
    }

    function formatMusicTime(seconds) {
        if (!Number.isFinite(seconds) || seconds <= 0) {
            return '0:00';
        }

        const rounded = Math.floor(seconds);
        const minutes = Math.floor(rounded / 60);
        const remainingSeconds = rounded % 60;
        return `${minutes}:${String(remainingSeconds).padStart(2, '0')}`;
    }

    function getFileStem(path) {
        const name = String(path || '').split(/[\\/]/).pop() || '';
        if (name.startsWith('.') && name.indexOf('.', 1) < 0) {
            return name;
        }

        return name.replace(/\.[^.]+$/, '');
    }

    function normalizeSearchText(value) {
        return String(value || '').trim().toLocaleLowerCase();
    }

    function getWindowScrollX() {
        return window.scrollX || 0;
    }

    function getWindowScrollY() {
        return window.scrollY || 0;
    }

    function startDrag(root, canvas, widget, event, dashboardState, onChange = () => {}) {
        const canvasRect = canvas.getBoundingClientRect();
        const widgetRect = widget.getBoundingClientRect();
        const startX = event.clientX;
        const startY = event.clientY;
        const startScrollX = getWindowScrollX();
        const startScrollY = getWindowScrollY();
        const startLeft = widgetRect.left - canvasRect.left + canvas.scrollLeft;
        const startTop = widgetRect.top - canvasRect.top + canvas.scrollTop;
        const selectedWidgets = getSelectedWidgets(canvas);
        const dragWidgets = selectedWidgets.length > 1 && widget.classList.contains('is-selected')
            ? selectedWidgets
            : [widget];
        const widgetPositions = dragWidgets.map((dragWidget) => ({
            widget: dragWidget,
            left: parsePixel(dragWidget.style.left),
            top: parsePixel(dragWidget.style.top)
        }));
        const activeStart = widgetPositions.find((item) => item.widget === widget) || { left: startLeft, top: startTop };
        const minStartLeft = widgetPositions.reduce((min, item) => Math.min(min, item.left), Number.POSITIVE_INFINITY);
        const minStartTop = widgetPositions.reduce((min, item) => Math.min(min, item.top), Number.POSITIVE_INFINITY);

        widget.setPointerCapture(event.pointerId);
        dragWidgets.forEach((dragWidget) => dragWidget.classList.add('is-moving'));

        const move = (moveEvent) => {
            autoScrollPageNearEdges(moveEvent);
            const scrollDeltaX = getWindowScrollX() - startScrollX;
            const nextLeft = Math.max(0, startLeft + moveEvent.clientX - startX + scrollDeltaX);
            const scrollDeltaY = getWindowScrollY() - startScrollY;
            const nextTop = Math.max(0, startTop + moveEvent.clientY - startY + scrollDeltaY);
            const deltaLeft = Math.max(snapIfNeeded(nextLeft, dashboardState) - activeStart.left, -minStartLeft);
            const deltaTop = Math.max(snapIfNeeded(nextTop, dashboardState) - activeStart.top, -minStartTop);

            widgetPositions.forEach((item) => {
                item.widget.style.left = `${item.left + deltaLeft}px`;
                item.widget.style.top = `${item.top + deltaTop}px`;
            });
            updateCanvasHeight(root, canvas, dashboardState);
        };

        const end = () => {
            dragWidgets.forEach((dragWidget) => dragWidget.classList.remove('is-moving'));
            widget.removeEventListener('pointermove', move);
            widget.removeEventListener('pointerup', end);
            widget.removeEventListener('pointercancel', end);
            updateCanvasHeight(root, canvas, dashboardState);
            onChange();
        };

        widget.addEventListener('pointermove', move);
        widget.addEventListener('pointerup', end);
        widget.addEventListener('pointercancel', end);
    }

    function autoScrollPageNearEdges(event) {
        const edgeSize = 90;
        const maxStep = 28;
        let scrollDelta = 0;
        let scrollDeltaX = 0;

        if (event.clientY > window.innerHeight - edgeSize) {
            scrollDelta = Math.ceil(((event.clientY - (window.innerHeight - edgeSize)) / edgeSize) * maxStep);
        } else if (event.clientY < edgeSize) {
            scrollDelta = -Math.ceil(((edgeSize - event.clientY) / edgeSize) * maxStep);
        }

        if (event.clientX > window.innerWidth - edgeSize) {
            scrollDeltaX = Math.ceil(((event.clientX - (window.innerWidth - edgeSize)) / edgeSize) * maxStep);
        } else if (event.clientX < edgeSize) {
            scrollDeltaX = -Math.ceil(((edgeSize - event.clientX) / edgeSize) * maxStep);
        }

        if (scrollDelta !== 0 || scrollDeltaX !== 0) {
            window.scrollBy({ top: scrollDelta, left: scrollDeltaX, behavior: 'auto' });
        }
    }

    function startResize(root, canvas, widget, event, dashboardState, onChange = () => {}) {
        const startX = event.clientX;
        const startY = event.clientY;
        const startScrollX = getWindowScrollX();
        const startWidth = widget.offsetWidth;
        const startHeight = widget.offsetHeight;

        widget.setPointerCapture(event.pointerId);
        widget.classList.add('is-resizing');

        const move = (moveEvent) => {
            autoScrollPageNearEdges(moveEvent);
            const scrollDeltaX = getWindowScrollX() - startScrollX;
            const nextWidth = Math.max(minWidth, startWidth + moveEvent.clientX - startX + scrollDeltaX);
            const nextHeight = Math.max(minHeight, startHeight + moveEvent.clientY - startY);
            widget.style.width = `${snapSizeIfNeeded(nextWidth, minWidth, dashboardState)}px`;
            widget.style.height = `${snapSizeIfNeeded(nextHeight, minHeight, dashboardState)}px`;
            updateCanvasHeight(root, canvas, dashboardState);
        };

        const end = () => {
            widget.classList.remove('is-resizing');
            widget.removeEventListener('pointermove', move);
            widget.removeEventListener('pointerup', end);
            widget.removeEventListener('pointercancel', end);
            updateCanvasHeight(root, canvas, dashboardState);
            onChange();
        };

        widget.addEventListener('pointermove', move);
        widget.addEventListener('pointerup', end);
        widget.addEventListener('pointercancel', end);
    }

    function snapWidgetToGrid(widget, dashboardState) {
        if (!dashboardState?.alignToGrid) {
            return;
        }

        widget.style.left = `${snapIfNeeded(parsePixel(widget.style.left), dashboardState)}px`;
        widget.style.top = `${snapIfNeeded(parsePixel(widget.style.top), dashboardState)}px`;
        widget.style.width = `${snapSizeIfNeeded(widget.offsetWidth, minWidth, dashboardState)}px`;
        widget.style.height = `${snapSizeIfNeeded(widget.offsetHeight, minHeight, dashboardState)}px`;
    }

    function snapAllWidgetsToGrid(canvas, dashboardState) {
        canvas.querySelectorAll('[data-dashboard-widget]').forEach((widget) => {
            snapWidgetToGrid(widget, dashboardState);
        });
    }

    function snapIfNeeded(value, dashboardState) {
        if (!dashboardState?.alignToGrid) {
            return Math.round(value);
        }

        const gridSize = dashboardState.gridSize || defaultGridSize;
        return Math.round(value / gridSize) * gridSize;
    }

    function snapSizeIfNeeded(value, min, dashboardState) {
        const snapped = snapIfNeeded(value, dashboardState);
        return Math.max(min, snapped);
    }

    function updateAlignToGridState(root, alignToggle, enabled) {
        root.dataset.alignToGrid = enabled ? 'true' : 'false';
        root.classList.toggle('is-aligning-to-grid', enabled);
        root.classList.toggle('is-free-placement', !enabled);
        if (alignToggle) {
            alignToggle.checked = enabled;
        }
    }

    function updateCanvasHeight(root, canvas, dashboardState) {
        const widgets = Array.from(canvas.querySelectorAll('[data-dashboard-widget]'));
        const lowestWidgetBottom = widgets
            .reduce((max, widget) => Math.max(max, parsePixel(widget.style.top) + widget.offsetHeight), 0);
        const isEditing = root.classList.contains('is-editing');
        let nextHeight = isEditing
            ? Math.max(
                getMinCanvasHeight(root, canvas, dashboardState),
                lowestWidgetBottom + (dashboardState?.bottomPadding ?? parsePositiveInteger(root.dataset.canvasBottomPadding, defaultBottomPadding)))
            : widgets.length > 0
                ? lowestWidgetBottom + (dashboardState?.viewBottomPadding ?? parsePositiveInteger(root.dataset.canvasViewBottomPadding, defaultViewBottomPadding))
                : (dashboardState?.emptyCanvasHeight ?? parsePositiveInteger(root.dataset.emptyCanvasHeight, defaultEmptyCanvasHeight));
        if (isEditing && dashboardState) {
            dashboardState.editCanvasHeight = Math.max(
                dashboardState.editCanvasHeight || 0,
                nextHeight,
                Math.ceil(canvas.getBoundingClientRect().height));
            nextHeight = dashboardState.editCanvasHeight;
        } else if (dashboardState) {
            dashboardState.editCanvasHeight = 0;
        }
        canvas.style.setProperty('--dashboard-canvas-height', `${Math.ceil(nextHeight)}px`);
        updateCanvasWidth(root, canvas, dashboardState);
    }

    function updateCanvasWidth(root, canvas, dashboardState) {
        const widgets = Array.from(canvas.querySelectorAll('[data-dashboard-widget]'));
        const lowestWidgetRight = widgets
            .reduce((max, widget) => Math.max(max, parsePixel(widget.style.left) + widget.offsetWidth), 0);
        const isEditing = root.classList.contains('is-editing');
        if (lowestWidgetRight <= 0) {
            canvas.style.setProperty('--dashboard-canvas-width', '100%');
            document.documentElement.style.setProperty('--portal-page-chrome-width', '100%');
            if (!isEditing && dashboardState) {
                dashboardState.editCanvasWidth = 0;
            }
            return;
        }

        const canvasLeft = Math.max(0, canvas.getBoundingClientRect().left);
        const viewportWidth = document.documentElement.clientWidth || window.innerWidth;
        const padding = isEditing
            ? dashboardState?.bottomPadding ?? parsePositiveInteger(root.dataset.canvasBottomPadding, defaultBottomPadding)
            : dashboardState?.viewBottomPadding ?? parsePositiveInteger(root.dataset.canvasViewBottomPadding, defaultViewBottomPadding);
        let canvasWidth = Math.max(0, Math.ceil(lowestWidgetRight + padding));
        if (isEditing && dashboardState) {
            dashboardState.editCanvasWidth = Math.max(
                dashboardState.editCanvasWidth || 0,
                canvasWidth,
                Math.ceil(canvas.getBoundingClientRect().width));
            canvasWidth = dashboardState.editCanvasWidth;
        } else if (dashboardState) {
            dashboardState.editCanvasWidth = 0;
        }
        const pageWidth = Math.max(viewportWidth, Math.ceil(canvasLeft + canvasWidth));

        canvas.style.setProperty('--dashboard-canvas-width', `${canvasWidth}px`);
        document.documentElement.style.setProperty('--portal-page-chrome-width', `${pageWidth}px`);
    }

    function getMinCanvasHeight(root, canvas, dashboardState) {
        const configuredMin = dashboardState?.minCanvasHeight ?? parsePositiveInteger(root.dataset.minCanvasHeight, defaultMinCanvasHeight);
        const available = window.innerHeight - canvas.getBoundingClientRect().top - 32;
        return Math.max(configuredMin, available);
    }

    function parsePositiveInteger(value, fallback) {
        const parsed = parseInt(value || '', 10);
        return Number.isFinite(parsed) && parsed > 0 ? parsed : fallback;
    }

    function parseNullableInteger(value) {
        if (value === null || value === undefined || String(value).trim() === '') {
            return null;
        }

        const parsed = parseInt(value, 10);
        return Number.isFinite(parsed) ? parsed : null;
    }

    function normalizeColumnCount(value) {
        const parsed = parseNullableInteger(value);
        return parsed && parsed >= 1 && parsed <= 5 ? parsed : 1;
    }

    function normalizeAdminOverviewSize(value) {
        const parsed = parseNullableInteger(value);
        return parsed === 1 || parsed === 2 ? parsed : 0;
    }

    function normalizePresetZoom(value) {
        const normalized = String(value || '').trim().toLowerCase();
        return normalized === 'small' || normalized === 'large' ? normalized : 'default';
    }

    function getWidgetPresetZoom(widget) {
        const preset = normalizePresetZoom(widget?.dataset?.widgetStringData);
        if (preset !== 'default' || String(widget?.dataset?.widgetStringData || '').trim()) {
            return preset;
        }

        if (widget?.dataset?.widgetPayload === 'admin-overview') {
            const legacySize = normalizeAdminOverviewSize(widget.dataset.widgetIntData);
            if (legacySize === 1) {
                return 'small';
            }

            if (legacySize === 2) {
                return 'large';
            }
        }

        return 'default';
    }

    function normalizeContentScale(value) {
        const parsed = parseNullableInteger(value);
        if (parsed === null) {
            return 100;
        }

        return Math.max(25, Math.min(200, parsed));
    }

    function formatScaleFactor(contentScale) {
        const factor = normalizeContentScale(contentScale) / 100;
        return factor.toFixed(3);
    }

    function syncWidgetContentScaleControls(widget, contentScale) {
        widget.querySelectorAll('[data-widget-content-scale-control]').forEach((container) => {
            const value = String(contentScale);
            const range = container.querySelector('[data-widget-content-scale-range]');
            const input = container.querySelector('[data-widget-content-scale-input]');
            if (range) {
                range.value = value;
            }
            if (input && input.value !== value) {
                input.value = value;
            }
        });
    }

    function normalizeBlankWidgetVariant(value) {
        const parsed = parseNullableInteger(value);
        return parsed && parsed >= 1 && parsed <= 2 ? parsed : 0;
    }

    function normalizeBlankWidgetImageId(value) {
        const parsed = parseNullableInteger(value);
        return parsed && parsed > 0 ? parsed : 0;
    }

    function isModuleFragmentWidgetType(widgetType) {
        return widgetType === 'module-fragment';
    }

    // Two retries per widget instance and page view, including snapshot/draft restores.
    // Definition IDs are shared by distinct instances and must never key this budget.
    const moduleFragmentRequests = new WeakMap();
    const moduleFragmentRetryDelays = [2000, 5000];
    const moduleFragmentTimeoutMilliseconds = 15000;

    function getModuleFragmentRequest(root, element) {
        if (!moduleFragmentRequests.has(root)) {
            moduleFragmentRequests.set(root, new Map());
        }
        const requests = moduleFragmentRequests.get(root);
        const key = element.dataset.userActiveWidgetId || element;
        if (!requests.has(key)) {
            requests.set(key, { attempts: 0, started: false, active: null });
        }
        return requests.get(key);
    }

    function showModuleFragmentUnavailable(root, pending) {
        delete pending.dataset.moduleFragmentRetry;
        pending.classList.remove('is-loading');
        pending.classList.add('is-unavailable');
        const placeholder = pending.querySelector('.dashboard-module-fragment__placeholder');
        if (placeholder) {
            placeholder.textContent = root.dataset.moduleFragmentUnavailableLabel || 'The widget could not be loaded.';
        }
    }

    function initializeModuleFragment(root, element) {
        const pending = element.querySelector('[data-module-fragment]');
        if (!pending || !pending.classList.contains('is-loading')) {
            return;
        }
        const widget = {
            widgetId: element.dataset.widgetId || pending.dataset.moduleFragmentWidgetId,
            width: parseFloat(element.style.width) || 0
        };
        if (!widget.widgetId || !root.dataset.moduleFragmentUrl) {
            showModuleFragmentUnavailable(root, pending);
        } else if (pending.dataset.moduleFragmentRetry === 'timeout') {
            scheduleModuleFragmentRetry(root, element, widget);
        } else {
            loadModuleFragment(root, element, widget);
        }
    }

    function beginModuleFragmentRequest(state, element, pending) {
        if (state.active?.element === element && state.active.pending === pending) {
            return null;
        }
        if (state.active?.timer != null) {
            window.clearTimeout(state.active.timer);
        }
        state.active?.controller?.abort();
        const active = { element, pending, timer: null };
        state.active = active;
        return active;
    }

    function scheduleModuleFragmentRetry(root, element, widget) {
        const pending = element.querySelector('[data-module-fragment]');
        if (!pending || pending.dataset.moduleFragmentRetry !== 'timeout') {
            return;
        }
        const state = getModuleFragmentRequest(root, element);
        state.started = true;
        const active = beginModuleFragmentRequest(state, element, pending);
        if (!active) {
            return;
        }
        if (state.attempts >= moduleFragmentRetryDelays.length || !root.dataset.moduleFragmentUrl) {
            state.active = null;
            showModuleFragmentUnavailable(root, pending);
            return;
        }
        active.timer = window.setTimeout(() => {
            if (state.active !== active) {
                return;
            }
            state.active = null;
            if (!root.contains(element) || element.querySelector('[data-module-fragment]') !== pending) {
                return;
            }
            state.attempts += 1;
            loadModuleFragment(root, element, widget, true);
        }, moduleFragmentRetryDelays[state.attempts]);
    }

    function createModuleFragmentPlaceholder(root) {
        const container = document.createElement('div');
        container.className = 'dashboard-module-fragment is-loading';
        container.dataset.moduleFragment = '';
        const placeholder = document.createElement('div');
        placeholder.className = 'dashboard-module-fragment__placeholder';
        placeholder.textContent = root.dataset.moduleFragmentLoadingLabel || 'The widget is loading…';
        placeholder.setAttribute('aria-live', 'polite');
        container.appendChild(placeholder);
        return container;
    }

    // A widget added without a page reload asks the Portal for the fragment; the Portal
    // fetches and sanitizes it server-side exactly as on a full page load, so the
    // response is the same partial the page itself renders.
    async function loadModuleFragment(root, element, widget, isRetry = false) {
        const pending = element.querySelector('[data-module-fragment]');
        if (!pending) {
            return;
        }
        if (!root.dataset.moduleFragmentUrl) {
            showModuleFragmentUnavailable(root, pending);
            return;
        }

        const state = getModuleFragmentRequest(root, element);
        if (!isRetry && state.started && state.active?.element !== element) {
            pending.dataset.moduleFragmentRetry = 'timeout';
            scheduleModuleFragmentRetry(root, element, widget);
            return;
        }
        const active = beginModuleFragmentRequest(state, element, pending);
        if (!active) {
            return;
        }
        const showUnavailable = () => showModuleFragmentUnavailable(root, pending);
        state.started = true;
        active.controller = new AbortController();
        let timedOut = false;
        // Covers response headers AND the response body. Aborting fetch releases both.
        active.timer = window.setTimeout(() => {
            timedOut = true;
            active.controller.abort();
        }, moduleFragmentTimeoutMilliseconds);

        try {
            const url = new URL(root.dataset.moduleFragmentUrl, window.location.href);
            url.searchParams.set('widgetId', String(widget.widgetId));
            url.searchParams.set('width', String(Math.round(element.getBoundingClientRect().width) || widget.width || 0));
            const response = await fetch(url.toString(), {
                credentials: 'same-origin',
                signal: active.controller.signal,
                headers: { Accept: 'text/html' }
            });
            if (!response.ok || isDashboardLoginRedirect(response)) {
                showUnavailable();
                return;
            }

            const template = document.createElement('template');
            template.innerHTML = await response.text();
            const loaded = template.content.querySelector('[data-module-fragment]');
            if (!loaded) {
                showUnavailable();
                return;
            }

            if (state.active === active && root.contains(element)
                && element.querySelector('[data-module-fragment]') === pending) {
                pending.replaceWith(loaded);
                noteModuleFragmentLoaded(root, element);
            }
        } catch {
            if (state.active === active && root.contains(element)
                && element.querySelector('[data-module-fragment]') === pending) {
                if (timedOut) {
                    pending.dataset.moduleFragmentRetry = 'timeout';
                } else {
                    showUnavailable();
                }
            }
        } finally {
            window.clearTimeout(active.timer);
            if (state.active === active) {
                state.active = null;
                if (root.contains(element)) {
                    scheduleModuleFragmentRetry(root, element, widget);
                }
            }
        }
    }

    // --- module fragment refresh ------------------------------------------
    // A module that wants its widget fetched again puts data-widget-refresh="<seconds>"
    // (the least often it wants that) on its fragment; the Portal carries it to the
    // container as data-module-fragment-refresh. The dashboard fetches such widgets
    // again at the user's interval (the menu's choice, kept per user; 0 is off), or at
    // the module's own pace when that is slower, one widget at a time, and never one
    // whose settings popup is open. A hidden tab waits; a tab shown again catches up.
    // "Refresh now" fetches them all at once, whatever the interval, then waits
    // a cooldown before it can again.
    const moduleFragmentRefreshers = new WeakMap();
    const moduleFragmentRefreshTickMs = 5000;
    // "Refresh now" fetches every refreshing widget at once, past the user's
    // interval and the modules' own. It then waits before it can again: a
    // moment after the first two clicks within a minute (a second look is
    // cheap and "now" should mean now), and a good while after the third and
    // later, so a hand on the button cannot turn into a stream of fetches.
    const moduleFragmentRefreshNowShortCooldownMs = 2000;
    const moduleFragmentRefreshNowLongCooldownMs = 15000;
    const moduleFragmentRefreshNowFreeClicks = 2;
    const moduleFragmentRefreshNowWindowMs = 60000;

    // The clicks still within the window, with this one, and the wait this one
    // earns. Pure, so the tests can walk a sequence of clicks.
    function takeRefreshNowClick(clicks, now) {
        const recent = clicks.filter((at) => now - at < moduleFragmentRefreshNowWindowMs);
        recent.push(now);
        return {
            clicks: recent,
            cooldownMs: recent.length > moduleFragmentRefreshNowFreeClicks
                ? moduleFragmentRefreshNowLongCooldownMs
                : moduleFragmentRefreshNowShortCooldownMs
        };
    }
    const moduleFragmentRefreshChoices = [0, 30, 60, 300];
    const moduleFragmentRefreshDefault = 60;

    function parseRefreshIntervalSeconds(value) {
        const parsed = parseInt(value, 10);
        return moduleFragmentRefreshChoices.includes(parsed) ? parsed : moduleFragmentRefreshDefault;
    }

    function getModuleFragmentRefreshSeconds(element) {
        const fragment = element.querySelector('[data-module-fragment]');
        const seconds = fragment ? parseInt(fragment.dataset.moduleFragmentRefresh, 10) : NaN;
        if (!(seconds > 0) || fragment.classList.contains('is-loading') || fragment.classList.contains('is-unavailable')) {
            return 0;
        }
        return seconds;
    }

    // Which widgets are due at `now`: pure, so it can be tested on its own. A
    // widget whose settings popup is open is left alone until it closes. The
    // wait counts from the last attempt as well as the last success, so a widget
    // that fails is tried again on the interval, not on every tick.
    function getModuleFragmentRefreshDue(root, now, force = false) {
        const intervalSeconds = parseRefreshIntervalSeconds(root.dataset.refreshInterval);
        if (!force && intervalSeconds === 0) {
            return [];
        }
        const due = [];
        root.querySelectorAll('[data-dashboard-widget]').forEach((element) => {
            const own = getModuleFragmentRefreshSeconds(element);
            if (!own || activeWidgetPopup?.ownerWidget === element) {
                return;
            }
            const last = Math.max(
                parseFloat(element.dataset.moduleFragmentRefreshedAt) || 0,
                parseFloat(element.dataset.moduleFragmentAttemptedAt) || 0);
            if (force || now - last >= Math.max(intervalSeconds, own) * 1000) {
                due.push(element);
            }
        });
        return due;
    }

    function formatDashboardClock(at) {
        const meta = typeof document.querySelector === 'function' ? document.querySelector('meta[name="omp-time-zone"]') : null;
        const options = { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' };
        try {
            return new Intl.DateTimeFormat(undefined, { ...options, timeZone: meta?.getAttribute('content') || undefined }).format(new Date(at));
        } catch {
            return new Intl.DateTimeFormat(undefined, options).format(new Date(at));
        }
    }

    // The stamp over the title bar's right end says when the widget's content
    // was fetched; it moves only on a successful fetch, so it stands still
    // exactly when refreshes stop going through. It is a child of the widget,
    // not of the title bar: the draft and the layout save read the title bar's
    // text as the title, and the stamp must not become part of it.
    function markModuleFragmentRefreshed(root, element, at = Date.now()) {
        element.dataset.moduleFragmentRefreshedAt = String(at);
        if (!element.querySelector('[data-widget-titlebar]') || typeof document.createElement !== 'function') {
            return;
        }
        let stamp = element.querySelector(':scope > [data-widget-updated]');
        if (!stamp) {
            stamp = document.createElement('span');
            stamp.className = 'dashboard-widget__updated';
            stamp.setAttribute('data-widget-updated', '');
            element.appendChild?.(stamp);
            element.classList?.add?.('has-refresh-stamp');
        }
        stamp.textContent = (root.dataset.refreshUpdatedLabel || 'Updated {0}').replace('{0}', formatDashboardClock(at));
    }

    function noteModuleFragmentLoaded(root, element) {
        if (!getModuleFragmentRefreshSeconds(element)) {
            return;
        }
        markModuleFragmentRefreshed(root, element);
        moduleFragmentRefreshers.get(root)?.schedule?.();
    }

    // Fetches one widget's fragment again and swaps it in. Only a loaded fragment
    // replaces the one on screen: a placeholder would take a working widget away
    // for a hiccup the next tick recovers from.
    async function refreshModuleFragment(root, element) {
        const current = element.querySelector('[data-module-fragment]');
        const widgetId = element.dataset.widgetId || current?.dataset.moduleFragmentWidgetId;
        if (!current || !widgetId || !root.dataset.moduleFragmentUrl) {
            return false;
        }
        element.dataset.moduleFragmentAttemptedAt = String(Date.now());
        const controller = new AbortController();
        const timer = window.setTimeout(() => controller.abort(), moduleFragmentTimeoutMilliseconds);
        try {
            const url = new URL(root.dataset.moduleFragmentUrl, window.location.href);
            url.searchParams.set('widgetId', String(widgetId));
            url.searchParams.set('width', String(Math.round(element.getBoundingClientRect().width) || parseFloat(element.style.width) || 0));
            // A refresh wants what the module shows now, not the Portal's cached
            // copy of the last page load. The handler binds a bool, which takes
            // "true" but not "1".
            url.searchParams.set('fresh', 'true');
            const response = await fetch(url.toString(), {
                credentials: 'same-origin',
                signal: controller.signal,
                headers: { Accept: 'text/html' }
            });
            if (!response.ok || isDashboardLoginRedirect(response)) {
                return false;
            }
            const template = document.createElement('template');
            template.innerHTML = await response.text();
            const loaded = template.content.querySelector('[data-module-fragment]');
            if (!loaded || loaded.classList.contains('is-loading') || loaded.classList.contains('is-unavailable')) {
                return false;
            }
            if (!root.contains(element) || element.querySelector('[data-module-fragment]') !== current
                || activeWidgetPopup?.ownerWidget === element) {
                return false;
            }
            current.replaceWith(loaded);
            markModuleFragmentRefreshed(root, element);
            return true;
        } catch {
            return false;
        } finally {
            window.clearTimeout(timer);
        }
    }

    // One pass over the widgets that are due (every refreshing widget when
    // forced). A pass asked for while one is under way joins it: a forced one
    // runs right after, so "Refresh now" during a tick's pass is not lost.
    function runModuleFragmentRefresh(root, refresher, force = false) {
        if (refresher.running) {
            refresher.forcePending = refresher.forcePending || force;
            return refresher.running;
        }
        refresher.running = (async () => {
            let forced = force;
            try {
                for (;;) {
                    refresher.forcePending = false;
                    for (const element of getModuleFragmentRefreshDue(root, Date.now(), forced)) {
                        if (root.contains(element)) {
                            await refreshModuleFragment(root, element);
                        }
                    }
                    if (!refresher.forcePending) {
                        break;
                    }
                    forced = true;
                }
            } finally {
                refresher.running = null;
                refresher.forcePending = false;
            }
        })();
        return refresher.running;
    }

    function startModuleFragmentRefresh(root) {
        if (moduleFragmentRefreshers.has(root)) {
            return;
        }
        const refresher = { timer: 0, running: null, forcePending: false };
        moduleFragmentRefreshers.set(root, refresher);
        const now = Date.now();
        let anyRefreshing = false;
        root.querySelectorAll('[data-dashboard-widget]').forEach((element) => {
            if (getModuleFragmentRefreshSeconds(element)) {
                anyRefreshing = true;
                markModuleFragmentRefreshed(root, element, now);
            }
        });
        // The tick is cheap (a scan of the widgets) and only runs while something
        // can come of it: a refreshing widget, an interval, a visible tab.
        refresher.schedule = () => {
            window.clearTimeout(refresher.timer);
            refresher.timer = 0;
            if (parseRefreshIntervalSeconds(root.dataset.refreshInterval) === 0 || document.visibilityState === 'hidden') {
                return;
            }
            refresher.timer = window.setTimeout(async () => {
                refresher.timer = 0;
                await runModuleFragmentRefresh(root, refresher);
                refresher.schedule();
            }, moduleFragmentRefreshTickMs);
        };
        document.addEventListener('visibilitychange', () => {
            if (document.visibilityState === 'visible') {
                runModuleFragmentRefresh(root, refresher).then(() => refresher.schedule());
            } else {
                refresher.schedule();
            }
        });
        if (anyRefreshing) {
            refresher.schedule();
        }
    }

    function refreshModuleFragmentsNow(root) {
        const refresher = moduleFragmentRefreshers.get(root);
        return refresher ? runModuleFragmentRefresh(root, refresher, true) : Promise.resolve();
    }

    function applyModuleFragmentRefreshInterval(root, seconds) {
        root.dataset.refreshInterval = String(parseRefreshIntervalSeconds(seconds));
        moduleFragmentRefreshers.get(root)?.schedule?.();
    }

    // The pin grip left of the back button: pressed, the row stays fanned out
    // whatever the pointer does (the menu's is-pinned class; the CSS treats it
    // like a hover). Remembered per user in this browser, under the same
    // per-user key the draft uses, so a shared workstation keeps users apart.
    const dashboardMenuPinStoragePrefix = 'omp.dashboard.editMenuPinned:';

    function bindDashboardMenuPin(root) {
        const pin = root.querySelector('[data-dashboard-menu-pin]');
        const menu = pin?.closest('.dashboard-edit-menu');
        if (!pin || !menu) {
            return;
        }
        const dashboardMenuPinStorageKey = `${dashboardMenuPinStoragePrefix}${root.dataset.dashboardDraftKey || 'anonymous'}`;
        const apply = (pinned) => {
            menu.classList.toggle('is-pinned', pinned);
            pin.setAttribute('aria-pressed', pinned ? 'true' : 'false');
        };
        let pinned = false;
        try {
            pinned = window.localStorage.getItem(dashboardMenuPinStorageKey) === 'true';
        } catch {
            // Storage blocked: the pin holds for this page view only.
        }
        apply(pinned);
        pin.addEventListener('click', () => {
            pinned = !pinned;
            apply(pinned);
            try {
                window.localStorage.setItem(dashboardMenuPinStorageKey, pinned ? 'true' : 'false');
            } catch {
                // Storage blocked: the pin holds for this page view only.
            }
        });
    }

    // The drag grip above the pin moves the whole menu: a pointer drag (or the
    // arrow keys on the grip) places it anywhere the fanned-out row still
    // fits, the place is remembered per user in this browser, and a
    // double-click on the grip (or the "Put the menu back" button in the
    // user's settings, which clears the stored place) returns it to the
    // bottom-left corner. A placed menu is positioned from its
    // top-left corner. What is stored is where the menu stands, clamped into
    // view; a resize or the start of editing clamps it again.
    const dashboardMenuPositionStoragePrefix = 'omp.dashboard.editMenuPosition:';
    const dashboardMenuViewportMargin = 8;
    // The grips column stands this far left of the menu's box while editing.
    const dashboardMenuGripsReservePx = 27;
    const dashboardMenuDragThresholdPx = 3;
    const dashboardMenuKeyStepPx = 8;
    // The page's fixed header (the top bar, and the portal navbar when it is
    // on) lies over the dashboard and its menu: nothing of the menu may stand
    // under it. Returns the header's lower edge in viewport pixels, or 0 when
    // the page has no fixed header.
    const dashboardFixedHeaderBottom = () => {
        const header = document.querySelector('.app-header');
        if (!header || window.getComputedStyle(header).position !== 'fixed') {
            return 0;
        }
        return Math.max(0, header.getBoundingClientRect().bottom);
    };
    // The fanned-out menu's width before editing has measured it on this page:
    // the back button, four tiles and the gaps between (the grips stand out
    // of flow to the left; the measured width is stored with the place and
    // replaces this).
    const dashboardMenuFannedWidthFallbackPx = 272;

    function bindDashboardMenuDrag(root) {
        const menu = root.querySelector('[data-dashboard-edit-menu]');
        const handle = menu?.querySelector('[data-dashboard-menu-drag]');
        if (!menu || !handle) {
            return;
        }
        const storageKey = `${dashboardMenuPositionStoragePrefix}${root.dataset.dashboardDraftKey || 'anonymous'}`;

        // The menu's footprint is its fanned-out width while editing (the row's
        // layout box, whatever the tiles' transforms do); outside editing the
        // tiles are not laid out, so the width used then is the one editing
        // measured last (stored with the place, so a fresh load knows it too),
        // and the start of editing measures and clamps again.
        let fannedWidth = 0;
        const grips = menu.querySelector('.dashboard-edit-menu__grips');
        const footprint = () => {
            // Measured only once the grips column has opened fully, so a width
            // taken mid-transition is never kept.
            if (root.classList.contains('is-editing') && menu.offsetWidth > 0 && (grips?.offsetWidth || 0) >= 18) {
                fannedWidth = menu.offsetWidth;
            }
            return { width: Math.max(menu.offsetWidth, fannedWidth || dashboardMenuFannedWidthFallbackPx), height: menu.offsetHeight };
        };
        // A menu dragged under the fixed header could not be reached again,
        // so the clamp keeps the menu below the header's edge.
        const clamp = (left, top) => {
            const { width, height } = footprint();
            const viewportWidth = document.documentElement.clientWidth || window.innerWidth;
            const viewportHeight = document.documentElement.clientHeight || window.innerHeight;
            // While editing the grips stand left of the box and must stay in view.
            const minLeft = dashboardMenuViewportMargin + (root.classList.contains('is-editing') ? dashboardMenuGripsReservePx : 0);
            const maxLeft = Math.max(minLeft, viewportWidth - width - dashboardMenuViewportMargin);
            const minTop = dashboardMenuViewportMargin + dashboardFixedHeaderBottom();
            const maxTop = Math.max(minTop, viewportHeight - height - dashboardMenuViewportMargin);
            return {
                left: Math.min(Math.max(minLeft, left), maxLeft),
                top: Math.min(Math.max(minTop, top), maxTop)
            };
        };
        // The place the user chose; null means the default corner.
        let chosen = null;
        const show = () => {
            if (!chosen) {
                menu.classList.remove('is-placed');
                menu.style.left = '';
                menu.style.top = '';
                return null;
            }
            const placed = clamp(chosen.left, chosen.top);
            menu.classList.add('is-placed');
            menu.style.left = `${Math.round(placed.left)}px`;
            menu.style.top = `${Math.round(placed.top)}px`;
            return placed;
        };
        const choose = (position, persist) => {
            chosen = position ? { left: Math.round(position.left), top: Math.round(position.top) } : null;
            const placed = show();
            if (placed) {
                chosen = { left: Math.round(placed.left), top: Math.round(placed.top) };
            }
            if (!persist) {
                return placed;
            }
            try {
                if (chosen) {
                    window.localStorage.setItem(storageKey, JSON.stringify({ ...chosen, width: fannedWidth || undefined }));
                } else {
                    window.localStorage.removeItem(storageKey);
                }
            } catch {
                // Storage blocked: the place holds for this page view only.
            }
            return placed;
        };
        const reset = () => choose(null, true);

        let stored = null;
        try {
            stored = JSON.parse(window.localStorage.getItem(storageKey) || 'null');
        } catch {
            stored = null;
        }
        if (stored && Number.isFinite(stored.left) && Number.isFinite(stored.top)) {
            if (Number.isFinite(stored.width) && stored.width > 0) {
                fannedWidth = stored.width;
            }
            choose(stored, false);
        }
        window.addEventListener('resize', show);
        const header = document.querySelector('.app-header');
        if (header && typeof ResizeObserver === 'function') {
            // The header's height can change without a window resize (its rows
            // wrap, the navbar is switched on): the clamp and an open refresh
            // list follow it.
            new ResizeObserver(() => {
                show();
                root.dispatchEvent(new CustomEvent('dashboard:header-resized'));
            }).observe(header);
        }
        root.addEventListener('dashboard:edit-mode', (event) => {
            if (event.detail?.editing) {
                // The tiles are still being laid out: clamp once the grips
                // column has slid out (its transition ends), with a timer in
                // case no transition runs.
                window.setTimeout(show, 240);
            }
        });
        grips?.addEventListener('transitionend', (event) => {
            if (event.propertyName === 'transform' && root.classList.contains('is-editing')) {
                show();
            }
        });

        // The drag: pointer capture on the grip, the menu following the pointer
        // from where it was grabbed once it has moved a few pixels; a grab that
        // moves less leaves the menu and its stored place as they were.
        let drag = null;
        handle.addEventListener('pointerdown', (event) => {
            if (event.button !== 0) {
                return;
            }
            const rect = menu.getBoundingClientRect();
            drag = {
                pointerId: event.pointerId,
                startX: event.clientX,
                startY: event.clientY,
                offsetX: event.clientX - rect.left,
                offsetY: event.clientY - rect.top,
                moved: false
            };
            try { handle.setPointerCapture(event.pointerId); } catch { /* a pointer the browser does not track */ }
            event.preventDefault();
        });
        handle.addEventListener('pointermove', (event) => {
            if (!drag || event.pointerId !== drag.pointerId) {
                return;
            }
            if (!drag.moved && Math.hypot(event.clientX - drag.startX, event.clientY - drag.startY) < dashboardMenuDragThresholdPx) {
                return;
            }
            if (!drag.moved) {
                // A move begins: the submenu, hanging from a tile, would be left
                // behind or off-screen, so it folds away.
                root.dispatchEvent(new CustomEvent('dashboard:menu-moving'));
            }
            drag.moved = true;
            menu.classList.add('is-dragging');
            choose({ left: event.clientX - drag.offsetX, top: event.clientY - drag.offsetY }, false);
        });
        const endDrag = (event) => {
            if (!drag || event.pointerId !== drag.pointerId) {
                return;
            }
            if (drag.moved && chosen) {
                // Where the menu stands now (a resize during the drag may have
                // moved it on).
                choose(chosen, true);
            }
            drag = null;
            menu.classList.remove('is-dragging');
            try { handle.releasePointerCapture(event.pointerId); } catch { /* already released */ }
        };
        handle.addEventListener('pointerup', endDrag);
        handle.addEventListener('pointercancel', endDrag);
        handle.addEventListener('dblclick', reset);
        // The keyboard moves the menu too: an arrow key steps it 8 px (32 with
        // Shift), from where it stands.
        handle.addEventListener('keydown', (event) => {
            const step = (event.shiftKey ? 4 : 1) * dashboardMenuKeyStepPx;
            const delta = { ArrowLeft: [-step, 0], ArrowRight: [step, 0], ArrowUp: [0, -step], ArrowDown: [0, step] }[event.key];
            if (!delta) {
                return;
            }
            event.preventDefault();
            const rect = menu.getBoundingClientRect();
            choose({ left: rect.left + delta[0], top: rect.top + delta[1] }, true);
        });
    }

    // The menu's interval tile (editors only: the menu is theirs). Its submenu
    // folds out above it and behaves like the top bar's menus: a hover opens
    // it and a hover away folds it, a click pins it open until a click again, a
    // click elsewhere or Escape. "Refresh now" heads the submenu, with a cooldown;
    // the interval choices follow a separator. The arrow keys walk the items. A
    // choice is saved with the other dashboard preferences and put back if the
    // save fails.
    function bindModuleFragmentRefreshMenu(root, token, state) {
        const menu = root.querySelector('[data-dashboard-refresh-menu]');
        const trigger = menu?.querySelector('[data-dashboard-refresh-trigger]');
        const list = menu?.querySelector('[data-dashboard-refresh-list]');
        if (!menu || !trigger || !list) {
            return;
        }
        const options = () => Array.from(list.querySelectorAll('[data-dashboard-refresh-option]'));
        const items = () => Array.from(list.querySelectorAll('[data-dashboard-refresh-now], [data-dashboard-refresh-option]'));
        const showChoice = (seconds) => {
            options().forEach((option) => {
                const isChoice = parseRefreshIntervalSeconds(option.dataset.dashboardRefreshOption) === seconds;
                option.setAttribute('aria-checked', isChoice ? 'true' : 'false');
                if (isChoice) {
                    trigger.title = (trigger.dataset.titleTemplate || '{0}').replace('{0}', option.textContent.trim());
                }
            });
        };
        let closeTimer = 0;
        // Pinned: opened by a click (or by the click that follows the hover a
        // touch emulates), so a hover away leaves it; only a click again, a
        // click elsewhere, Escape or focus leaving folds it. Unpinned: opened by
        // a hover, folded by a hover away.
        let pinned = false;
        // CSS anchor positioning (Chromium 129) places the list when the
        // browser has it (and the Popover API, which puts the list in the top
        // layer where its containing block is the viewport rather than the
        // transformed tile); otherwise the script positions it as before. The
        // script measures the placed list either way and corrects through the
        // same classes, so a browser whose anchor positioning is incomplete
        // still ends up with the list in view. See site.css,
        // .dashboard-refresh-menu__list[popover].
        let anchored = typeof HTMLElement.prototype.showPopover === 'function'
            && typeof CSS !== 'undefined'
            && CSS.supports('position-area: top')
            && CSS.supports('anchor-name: --dashboard-refresh-trigger');
        if (anchored) {
            list.setAttribute('popover', 'manual');
        }
        const showList = (open) => {
            if (!anchored) {
                return;
            }

            try {
                if (open) {
                    if (!list.matches(':popover-open')) {
                        list.showPopover();
                    }
                } else if (list.matches(':popover-open')) {
                    list.hidePopover();
                }
            } catch {
                // The top layer refused (the list is not in the document, or is
                // inside an inert ancestor): fall back to script positioning
                // for the rest of the page's life.
                anchored = false;
                list.removeAttribute('popover');
            }
        };
        const setOpen = (open, pin = false) => {
            window.clearTimeout(closeTimer);
            closeTimer = 0;
            if (!open) {
                showList(false);
            }
            list.hidden = !open;
            pinned = open && pin;
            trigger.setAttribute('aria-expanded', open ? 'true' : 'false');
            if (open) {
                showList(true);
                positionList();
            }
        };
        // The menu can stand anywhere: the list opens above its tile and along
        // its left edge unless the viewport (or the fixed header, which lies
        // over the list) leaves no room there, and follows a viewport or
        // header change while open. With too little room above, the list
        // opens on whichever side of the tile has more room, shortened to what
        // fits there and scrolling. The tile may still be tucked (a hover
        // opens the list as the row fans out), so its fanned-out place is what
        // counts: the tile's current transform is taken out of the measurement.
        const positionList = () => {
            menu.classList.remove('is-below', 'is-right');
            list.style.maxHeight = '';
            // In the top layer the list is not inside the tile's transform, so
            // there is nothing to take out of the measurement.
            const shift = anchored ? 0 : (() => {
                try { return new DOMMatrixReadOnly(window.getComputedStyle(menu).transform).e || 0; } catch { return 0; }
            })();
            const viewportWidth = document.documentElement.clientWidth || window.innerWidth;
            const viewportHeight = document.documentElement.clientHeight || window.innerHeight;
            const rect = list.getBoundingClientRect();
            if (rect.right - shift > viewportWidth) {
                menu.classList.add('is-right');
            }
            const topEdge = dashboardFixedHeaderBottom() + dashboardMenuViewportMargin;
            if (rect.top < topEdge) {
                const roomAbove = rect.bottom - topEdge;
                menu.classList.add('is-below');
                const roomBelow = viewportHeight - list.getBoundingClientRect().top - dashboardMenuViewportMargin;
                if (roomAbove >= roomBelow) {
                    menu.classList.remove('is-below');
                }
                list.style.maxHeight = `${Math.max(60, Math.max(roomAbove, roomBelow))}px`;
            }
        };
        const repositionOpenList = () => {
            if (!list.hidden) {
                positionList();
            }
        };
        window.addEventListener('resize', repositionOpenList);
        root.addEventListener('dashboard:header-resized', repositionOpenList);
        const isOpen = () => !list.hidden;
        showChoice(parseRefreshIntervalSeconds(root.dataset.refreshInterval));

        trigger.addEventListener('click', () => {
            if (isOpen() && pinned) {
                setOpen(false);
                return;
            }
            setOpen(true, true);
        });
        // A hover opens the choices and a hover away folds them, with a moment's
        // grace so the pointer can cross the gap to the list; the pointer coming
        // back in calls the fold-away off. A pinned list ignores the hover.
        menu.addEventListener('mouseenter', () => {
            window.clearTimeout(closeTimer);
            closeTimer = 0;
            if (!isOpen()) {
                setOpen(true, false);
            }
        });
        menu.addEventListener('mouseleave', () => {
            if (pinned) {
                return;
            }
            window.clearTimeout(closeTimer);
            closeTimer = window.setTimeout(() => setOpen(false), 250);
        });

        // "Refresh now", in two places with one cooldown between them: the
        // submenu's item and the floating button tucked behind the wrench. One
        // burst of fetches, then a cooldown both show counting down; a click
        // during it does nothing.
        const refreshNowButtons = [
            list.querySelector('[data-dashboard-refresh-now]'),
            root.querySelector('[data-dashboard-refresh-float]')
        ].filter(Boolean);
        refreshNowButtons.forEach((button) => {
            // The title at rest (the floating button's name; the item has none)
            // comes back once the wait is over.
            button.dataset.restTitle = button.title;
            const sizer = button.querySelector('[data-dashboard-refresh-wait-sizer]');
            if (sizer) {
                sizer.textContent = (button.dataset.waitUnit || '{0} s').replace('{0}', String(moduleFragmentRefreshNowLongCooldownMs / 1000));
            }
        });
        let refreshNowClicks = [];
        let refreshNowReadyAt = 0;
        let waitTimer = 0;
        const showRefreshNowWait = () => {
            window.clearTimeout(waitTimer);
            waitTimer = 0;
            // Never past the longest wait (a clock stepped backwards), so the text
            // never outgrows the sizer.
            const left = Math.min(Math.ceil((refreshNowReadyAt - Date.now()) / 1000), moduleFragmentRefreshNowLongCooldownMs / 1000);
            refreshNowButtons.forEach((button) => {
                const text = button.querySelector('[data-dashboard-refresh-wait-text]');
                if (left > 0) {
                    button.setAttribute('aria-disabled', 'true');
                    button.title = (button.dataset.waitTemplate || 'Available in {0} s').replace('{0}', String(left));
                    if (text) {
                        text.textContent = (button.dataset.waitUnit || '{0} s').replace('{0}', String(left));
                    }
                } else {
                    button.removeAttribute('aria-disabled');
                    button.title = button.dataset.restTitle || '';
                    if (text) {
                        text.textContent = '';
                    }
                }
            });
            if (left > 0) {
                waitTimer = window.setTimeout(showRefreshNowWait, 250);
            }
        };
        refreshNowButtons.forEach((button) => {
            button.addEventListener('click', () => {
                const now = Date.now();
                if (now < refreshNowReadyAt) {
                    return;
                }
                const taken = takeRefreshNowClick(refreshNowClicks, now);
                refreshNowClicks = taken.clicks;
                refreshNowReadyAt = now + taken.cooldownMs;
                showRefreshNowWait();
                if (list.contains(button)) {
                    setOpen(false);
                    trigger.focus();
                }
                refreshModuleFragmentsNow(root).catch(() => {});
            });
        });
        // Leaving edit mode folds the list away (and unpins it); so does the
        // menu starting to move.
        root.addEventListener('dashboard:edit-mode', (event) => {
            if (!event.detail?.editing && isOpen()) {
                setOpen(false);
            }
        });
        root.addEventListener('dashboard:menu-moving', () => {
            if (isOpen()) {
                setOpen(false);
            }
        });
        // Focus leaving the menu (a Tab out of it) folds the list away.
        menu.addEventListener('focusout', (event) => {
            if (isOpen() && !(event.relatedTarget && menu.contains(event.relatedTarget))) {
                setOpen(false);
            }
        });
        menu.addEventListener('keydown', (event) => {
            const all = items();
            const index = all.indexOf(document.activeElement);
            if (event.key === 'Escape' || (event.key === 'ArrowLeft' && index >= 0)) {
                setOpen(false);
                trigger.focus();
                event.preventDefault();
            } else if (event.key === 'ArrowRight' && document.activeElement === trigger) {
                setOpen(true, true);
                all[0]?.focus();
                event.preventDefault();
            } else if ((event.key === 'ArrowDown' || event.key === 'ArrowUp') && (index >= 0 || document.activeElement === trigger)) {
                setOpen(true, true);
                const step = event.key === 'ArrowDown' ? 1 : -1;
                const next = index < 0 ? (step > 0 ? 0 : all.length - 1) : (index + step + all.length) % all.length;
                all[next]?.focus();
                event.preventDefault();
            }
        });
        document.addEventListener('click', (event) => {
            if (isOpen() && !menu.contains(event.target)) {
                setOpen(false);
            }
        });

        options().forEach((option) => {
            option.addEventListener('click', async () => {
                const previous = parseRefreshIntervalSeconds(root.dataset.refreshInterval);
                const next = parseRefreshIntervalSeconds(option.dataset.dashboardRefreshOption);
                setOpen(false);
                trigger.focus();
                if (next === previous) {
                    return;
                }
                applyModuleFragmentRefreshInterval(root, next);
                state.refreshIntervalSeconds = next;
                showChoice(next);
                try {
                    await saveDashboardPreferences(root, token, state);
                } catch (error) {
                    state.refreshIntervalSeconds = previous;
                    applyModuleFragmentRefreshInterval(root, previous);
                    showChoice(previous);
                    handleDashboardSaveError(root, error);
                }
            });
        });
    }

    function isBlankWidgetPayload(payload) {
        return !payload || payload === 'blank-rectangle';
    }

    function isColumnCountWidgetPayload(payload) {
        return payload === 'portal-entry-favorites'
            || payload === 'portal-entry-list'
            || payload === 'portal-entry-combolist'
            || payload === 'content-pages';
    }

    function isPresetZoomWidgetPayload(payload) {
        return payload === 'admin-overview'
            || payload === 'weekday-date'
            || payload === 'user-roles'
            || payload === 'content-pages';
    }

    function isMainModuleFilterWidgetPayload(payload) {
        return payload === 'portal-entry-list'
            || payload === 'portal-entry-combolist';
    }

    function normalizeMainModuleFilterValue(value) {
        return String(value || '').trim().toLowerCase() === 'main-only'
            ? 'main-only'
            : '';
    }

    function getBlankWidgetStyleValue(widget) {
        const imageId = normalizeBlankWidgetImageId(widget?.dataset?.widgetStringData);
        if (imageId > 0) {
            return `image:${imageId}`;
        }

        return `static:${normalizeBlankWidgetVariant(widget?.dataset?.widgetIntData)}`;
    }

    function applyBlankWidgetStyleValue(widget, value) {
        const raw = String(value || '').trim();
        widget.__ompBlankWidgetSelectedLocalValue = '';
        widget.__ompBlankWidgetSelectedLocalUrl = '';
        if (raw.startsWith('image:')) {
            const imageId = normalizeBlankWidgetImageId(raw.slice('image:'.length));
            widget.dataset.widgetStringData = imageId > 0 ? String(imageId) : '';
            widget.dataset.widgetIntData = '';
            return;
        }

        const rawVariant = raw.startsWith('static:') ? raw.slice('static:'.length) : raw;
        const variant = normalizeBlankWidgetVariant(rawVariant);
        widget.dataset.widgetStringData = '';
        widget.dataset.widgetIntData = variant > 0 ? String(variant) : '';
    }

    function syncBlankWidgetStyleControls(widget, variant, imageId) {
        const value = imageId > 0 ? `image:${imageId}` : `static:${variant}`;
        widget.querySelectorAll('[data-blank-widget-style-control]').forEach((control) => {
            if (control.value !== value) {
                control.value = value;
            }
        });
    }

    function getBlankWidgetImageUrl(widget, imageId) {
        const root = widget?.closest?.('[data-dashboard-root]');
        const template = root?.dataset?.blankWidgetImageUrlTemplate || '';
        return template
            ? template.replace('__id__', encodeURIComponent(String(imageId)))
            : '';
    }

    function renderBlankWidgetVariant(widget, variant, imageId = 0) {
        const blank = widget.querySelector('[data-blank-widget]');
        if (!blank) {
            return;
        }

        let media = blank.querySelector('[data-blank-widget-media]');
        if (!media) {
            media = document.createElement('div');
            media.className = 'dashboard-widget__blank-media';
            media.dataset.blankWidgetMedia = '';
            const existingImage = blank.querySelector(':scope > img');
            if (existingImage) {
                media.appendChild(existingImage);
            }
            blank.prepend(media);
        }

        const imageSource = widget.__ompBlankWidgetSelectedLocalUrl
            || (imageId > 0
            ? getBlankWidgetImageUrl(widget, imageId)
            : variant > 0
                ? `/img/blank-widget/${variant}.gif`
                : '');
        blank.classList.toggle('dashboard-widget__blank--image', !!imageSource);
        blank.classList.toggle('dashboard-widget__blank--local', !!widget.__ompBlankWidgetSelectedLocalUrl);
        blank.dataset.blankWidgetVariant = variant > 0 ? String(variant) : '';
        blank.dataset.blankWidgetImageId = imageId > 0 ? String(imageId) : '';

        if (!imageSource) {
            media.replaceChildren();
            return;
        }

        let image = media.querySelector('img');
        if (!image) {
            image = document.createElement('img');
            image.alt = '';
            media.replaceChildren(image);
        }

        if (image.getAttribute('src') !== imageSource && image.src !== imageSource) {
            image.src = imageSource;
        }
    }

    function normalizeWidgetDataValue(value) {
        if (value === null || value === undefined) {
            return '';
        }

        return String(value).trim();
    }

    function canUseDashboardDraft(root) {
        return root?.dataset.canEdit === 'true' && !!root.dataset.dashboardDraftKey && storageAvailable();
    }

    function storageAvailable() {
        try {
            return typeof window.localStorage !== 'undefined';
        } catch {
            return false;
        }
    }

    function getDashboardDraftStorageKey(root) {
        if (!canUseDashboardDraft(root)) {
            return '';
        }

        return `${dashboardDraftStoragePrefix}${root.dataset.dashboardDraftKey}`;
    }

    function updateDashboardDraftState(root, canvas, state, isDirty) {
        if (!canUseDashboardDraft(root) || !root.classList.contains('is-editing')) {
            return;
        }

        if (!isDirty) {
            clearDashboardDraft(root, state);
            return;
        }

        scheduleDashboardDraftWrite(root, canvas, state);
    }

    function scheduleDashboardDraftWrite(root, canvas, state) {
        if (!canUseDashboardDraft(root)) {
            return;
        }

        if (state.draftWriteTimer) {
            window.clearTimeout(state.draftWriteTimer);
        }

        state.draftWriteSequence += 1;
        const draftWriteSequence = state.draftWriteSequence;
        state.draftWriteTimer = window.setTimeout(() => {
            if (state.draftWriteSequence !== draftWriteSequence) {
                return;
            }

            try {
                writeDashboardDraft(root, canvas, state);
            } finally {
                if (state.draftWriteSequence === draftWriteSequence) {
                    state.draftWriteTimer = 0;
                }
            }
        }, dashboardDraftWriteDelayMs);
    }

    function writeDashboardDraft(root, canvas, state) {
        const key = getDashboardDraftStorageKey(root);
        if (!key) {
            return;
        }

        const draft = {
            schemaVersion: dashboardDraftSchemaVersion,
            timestamp: Date.now(),
            dashboardKey: root.dataset.dashboardDraftKey,
            serverSignature: state.savedSignature || '',
            layoutSignature: getDashboardSignature(canvas, state),
            alignToGrid: !!state.alignToGrid,
            expandedCanvas: !!state.expandedCanvas,
            pendingRemovedWidgetIds: Array.from(state.pendingRemovedWidgetIds || []),
            widgets: Array.from(canvas.querySelectorAll('[data-dashboard-widget]'))
                .map((widget) => ({
                    userActiveWidgetId: parseInt(widget.dataset.userActiveWidgetId || '0', 10),
                    widgetId: parseInt(widget.dataset.widgetId || '0', 10),
                    widgetType: widget.dataset.widgetType || '',
                    payload: widget.dataset.widgetPayload || '',
                    title: widget.querySelector('[data-widget-titlebar]')?.textContent?.trim() || '',
                    offsetTop: parsePixel(widget.style.top),
                    offsetLeft: parsePixel(widget.style.left),
                    width: Math.round(widget.offsetWidth),
                    height: Math.round(widget.offsetHeight),
                    orderPriority: parseInt(widget.style.zIndex || '0', 10) || 0,
                    intData: parseNullableInteger(widget.dataset.widgetIntData),
                    stringData: normalizeWidgetDataValue(widget.dataset.widgetStringData),
                    contentScale: normalizeContentScale(widget.dataset.widgetContentScale),
                    hideTitlebarWhenViewing: widget.dataset.widgetTitlebarHidden === 'true'
                }))
        };

        try {
            window.localStorage.setItem(key, JSON.stringify(draft));
        } catch (error) {
            if (window.console && typeof window.console.warn === 'function') {
                window.console.warn('Could not write dashboard draft.', error);
            }
        }
    }

    function clearDashboardDraft(root, state) {
        if (state?.draftWriteTimer) {
            window.clearTimeout(state.draftWriteTimer);
            state.draftWriteTimer = 0;
        }
        if (state) {
            state.draftWriteSequence += 1;
        }

        const key = getDashboardDraftStorageKey(root);
        if (!key) {
            return;
        }

        try {
            window.localStorage.removeItem(key);
        } catch {
            // localStorage can be disabled by browser policy; draft support is best effort.
        }
    }

    function readDashboardDraft(root) {
        const key = getDashboardDraftStorageKey(root);
        if (!key) {
            return null;
        }

        try {
            const raw = window.localStorage.getItem(key);
            if (!raw) {
                return null;
            }

            const draft = JSON.parse(raw);
            if (!draft
                || draft.schemaVersion !== dashboardDraftSchemaVersion
                || draft.dashboardKey !== root.dataset.dashboardDraftKey
                || !Array.isArray(draft.widgets)
                || Date.now() - Number(draft.timestamp || 0) > dashboardDraftTtlMs) {
                window.localStorage.removeItem(key);
                return null;
            }

            return draft;
        } catch {
            try {
                window.localStorage.removeItem(key);
            } catch {
                // Ignore cleanup failures.
            }

            return null;
        }
    }

    function initDashboardDraftPrompt(root, canvas, token, state, onChange, afterRestore) {
        const draft = readDashboardDraft(root);
        if (!draft || draft.layoutSignature === getDashboardSignature(canvas, state)) {
            if (draft) {
                clearDashboardDraft(root, state);
            }
            return;
        }

        showDashboardDraftPrompt(root, () => {
            hideDashboardDraftPrompt(root);
            afterRestore?.();
            restoreDashboardDraft(root, canvas, token, state, draft, onChange);
            onChange();
        }, () => {
            clearDashboardDraft(root, state);
            hideDashboardDraftPrompt(root);
        });
    }

    function ensureDashboardDraftBanner(root) {
        let banner = root.querySelector('[data-dashboard-draft-banner]');
        if (banner) {
            return banner;
        }

        banner = document.createElement('div');
        banner.className = 'dashboard-draft-banner';
        banner.setAttribute('data-dashboard-draft-banner', '');
        banner.setAttribute('role', 'status');
        banner.setAttribute('aria-live', 'polite');

        const message = document.createElement('span');
        message.className = 'dashboard-draft-banner__message';
        message.setAttribute('data-dashboard-draft-message', '');
        banner.appendChild(message);

        const actions = document.createElement('span');
        actions.className = 'dashboard-draft-banner__actions';
        actions.setAttribute('data-dashboard-draft-actions', '');
        banner.appendChild(actions);

        const canvas = root.querySelector('[data-dashboard-canvas]');
        root.insertBefore(banner, canvas || root.firstChild);
        return banner;
    }

    function showDashboardDraftPrompt(root, restore, discard) {
        const banner = ensureDashboardDraftBanner(root);
        banner.classList.remove('dashboard-draft-banner--error');
        banner.querySelector('[data-dashboard-draft-message]').textContent =
            root.dataset.draftAvailableLabel || 'Unsaved local dashboard changes were found. Restore them?';

        const actions = banner.querySelector('[data-dashboard-draft-actions]');
        actions.replaceChildren(
            createDraftButton(root.dataset.draftRestoreLabel || 'Restore draft', restore, true),
            createDraftButton(root.dataset.draftDiscardLabel || 'Discard draft', discard, false));
        banner.hidden = false;
    }

    function showDashboardStatus(root, message) {
        const banner = ensureDashboardDraftBanner(root);
        banner.classList.add('dashboard-draft-banner--error');
        banner.querySelector('[data-dashboard-draft-message]').textContent = message;
        banner.querySelector('[data-dashboard-draft-actions]').replaceChildren();
        banner.hidden = false;
    }

    function hideDashboardDraftPrompt(root) {
        const banner = root.querySelector('[data-dashboard-draft-banner]');
        if (banner) {
            banner.hidden = true;
        }
    }

    function createDraftButton(text, handler, primary) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = primary ? 'btn btn-primary' : 'btn';
        button.textContent = text;
        button.addEventListener('click', handler);
        return button;
    }

    function restoreDashboardDraft(root, canvas, token, state, draft, onChange) {
        canvas.querySelectorAll('[data-dashboard-widget]').forEach(removeDashboardWidgetElement);
        state.pendingRemovedWidgetIds.clear();
        if (Array.isArray(draft.pendingRemovedWidgetIds)) {
            draft.pendingRemovedWidgetIds.forEach((id) => {
                const parsed = parseInt(id || '0', 10);
                if (parsed > 0) {
                    state.pendingRemovedWidgetIds.add(parsed);
                }
            });
        }
        state.addedWidgetIds.clear();
        state.alignToGrid = draft.alignToGrid !== false;
        state.expandedCanvas = draft.expandedCanvas !== false;
        updateAlignToGridState(root, root.querySelector('[data-dashboard-align-toggle]'), state.alignToGrid);
        updateExpandedCanvasState(root, null, state.expandedCanvas);

        let nextTemporaryId = state.nextTemporaryWidgetId;
        draft.widgets.forEach((item) => {
            let userActiveWidgetId = Number.isFinite(Number(item.userActiveWidgetId))
                ? Number(item.userActiveWidgetId)
                : 0;
            if (userActiveWidgetId === 0) {
                userActiveWidgetId = nextTemporaryId--;
            }

            const widget = createWidgetElement(root, {
                userActiveWidgetId,
                widgetId: item.widgetId,
                title: item.title,
                widgetType: item.widgetType,
                payload: item.payload,
                offsetTop: item.offsetTop,
                offsetLeft: item.offsetLeft,
                width: item.width,
                height: item.height,
                orderPriority: item.orderPriority,
                intData: item.intData,
                stringData: item.stringData || null,
                contentScale: item.contentScale,
                hideTitlebarWhenViewing: item.hideTitlebarWhenViewing === true
            });

            canvas.appendChild(widget);
            initializeModuleFragment(root, widget);
            if (userActiveWidgetId <= 0) {
                state.addedWidgetIds.add(userActiveWidgetId);
                nextTemporaryId = Math.min(nextTemporaryId, userActiveWidgetId - 1);
            }

            bindWidget(root, canvas, widget, token, () => getMaxOrder(canvas) + 1, state, onChange);
            bindEntryFavoriteToggles(root, widget, token);
            bindEntryListFilters(widget);
            bindDashboardMusicPlayers(widget);
            bindDashboardNotifications(widget);
        });

        state.nextTemporaryWidgetId = nextTemporaryId;
        updateWidgetSelectionState(root, canvas);
        updateEmptyState(canvas);
        updateCanvasHeight(root, canvas, state);
    }

    function handleDashboardSaveError(root, error) {
        const kind = error?.ompKind === 'network' ? 'network' : error?.ompKind === 'auth' ? 'auth' : 'server';
        if (kind === 'auth' || kind === 'network') {
            window.dispatchEvent(new CustomEvent(sessionStatusWarningEvent, { detail: { kind } }));
        }

        const message = kind === 'auth'
            ? root.dataset.draftSessionLostLabel || 'Your session appears to have expired. Sign in again before saving dashboard changes.'
            : kind === 'network'
                ? root.dataset.draftNetworkLostLabel || 'The server could not be reached. Your local dashboard draft was kept.'
                : root.dataset.draftSaveFailedLabel || 'Dashboard changes could not be saved. Your local draft was kept.';
        showDashboardStatus(root, message);
    }

    // One save at a time: a new widget is posted without an ID until the first
    // response arrives, so a parallel save would create it twice. A save asked
    // for meanwhile waits, and then sends only what is still unsaved. If the
    // first one failed, its own caller reports that and this one tries again.
    async function saveDashboardChanges(root, canvas, token, state) {
        let waited = false;
        while (state.savePromise) {
            waited = true;
            await state.savePromise.catch(() => {});
        }

        if (waited && getDashboardSignature(canvas, state) === state.savedSignature) {
            return;
        }

        state.savePromise = performDashboardSave(root, canvas, token, state);
        updateDashboardDirtyState(root, canvas, state);
        try {
            await state.savePromise;
        } finally {
            state.savePromise = null;
            updateDashboardDirtyState(root, canvas, state);
        }
    }

    async function performDashboardSave(root, canvas, token, state) {
        if (getDashboardSignature(canvas, state) !== (state.savedSignature || '')) {
            writeDashboardDraft(root, canvas, state);
        }

        const saved = await saveLayout(root, canvas, token, state);
        saved.removedWidgetIds.forEach((id) => state.pendingRemovedWidgetIds.delete(id));
        saved.addedWidgetIds.forEach((id) => state.addedWidgetIds.delete(id));
        state.savedSnapshot = saved.snapshot;
        state.savedSignature = saved.signature;
        if (getDashboardSignature(canvas, state) === state.savedSignature) {
            clearDashboardDraft(root, state);
        } else {
            writeDashboardDraft(root, canvas, state);
        }
        hideDashboardDraftPrompt(root);
    }

    // Save and Reset follow the same question: does the canvas differ from
    // what was last saved? Without a difference neither has anything to do,
    // so both sit disabled until the first change, and while a save is under way.
    function updateDashboardDirtyState(root, canvas, state, saveButton = root.querySelector('[data-dashboard-save]')) {
        const isDirty = getDashboardSignature(canvas, state) !== (state?.savedSignature || '');
        const isDisabled = !isDirty || !!state?.savePromise;
        root.classList.toggle('has-dashboard-changes', isDirty);
        for (const button of [saveButton, root.querySelector('[data-dashboard-reset-changes]')]) {
            if (button) {
                button.disabled = isDisabled;
                button.setAttribute('aria-disabled', String(isDisabled));
            }
        }

        return isDirty;
    }

    function getDashboardSignature(canvas, state) {
        const widgets = Array.from(canvas.querySelectorAll('[data-dashboard-widget]'))
            .map((widget) => ({
                userActiveWidgetId: parseInt(widget.dataset.userActiveWidgetId || '0', 10),
                widgetId: parseInt(widget.dataset.widgetId || '0', 10),
                offsetTop: parsePixel(widget.style.top),
                offsetLeft: parsePixel(widget.style.left),
                width: Math.round(widget.offsetWidth),
                height: Math.round(widget.offsetHeight),
                orderPriority: parseInt(widget.style.zIndex || '0', 10) || 0,
                title: '',
                intData: parseNullableInteger(widget.dataset.widgetIntData),
                stringData: normalizeWidgetDataValue(widget.dataset.widgetStringData),
                contentScale: normalizeContentScale(widget.dataset.widgetContentScale),
                hideTitlebarWhenViewing: widget.dataset.widgetTitlebarHidden === 'true'
            }))
            .sort(compareDashboardSignatureWidgets);

        return JSON.stringify({
            alignToGrid: !!state?.alignToGrid,
            expandedCanvas: !!state?.expandedCanvas,
            widgets
        });
    }

    function compareDashboardSignatureWidgets(left, right) {
        const idCompare = left.userActiveWidgetId - right.userActiveWidgetId;
        return idCompare !== 0 ? idCompare : left.widgetId - right.widgetId;
    }

    function requestDashboardDoneChoice(root) {
        const dialog = root.querySelector('[data-dashboard-unsaved-dialog]');
        if (!dialog || typeof dialog.showModal !== 'function') {
            return Promise.resolve(window.confirm(root.dataset.doneFallbackConfirm || 'Save changes?') ? 'save' : 'cancel');
        }

        const saveButton = dialog.querySelector('[data-dashboard-unsaved-save]');
        const discardButton = dialog.querySelector('[data-dashboard-unsaved-discard]');
        const cancelButton = dialog.querySelector('[data-dashboard-unsaved-cancel]');

        return new Promise((resolve) => {
            const finish = (choice) => {
                saveButton?.removeEventListener('click', save);
                discardButton?.removeEventListener('click', discard);
                cancelButton?.removeEventListener('click', cancel);
                dialog.removeEventListener('cancel', cancel);
                if (dialog.open) {
                    dialog.close();
                }

                resolve(choice);
            };
            const save = () => finish('save');
            const discard = () => finish('discard');
            const cancel = (event) => {
                event?.preventDefault();
                finish('cancel');
            };

            saveButton?.addEventListener('click', save);
            discardButton?.addEventListener('click', discard);
            cancelButton?.addEventListener('click', cancel);
            dialog.addEventListener('cancel', cancel);
            dialog.showModal();
            window.requestAnimationFrame(() => {
                saveButton?.focus();
            });
        });
    }

    async function saveLayout(root, canvas, token, state) {
        if (state?.alignToGrid) {
            snapAllWidgetsToGrid(canvas, state);
            updateCanvasHeight(root, canvas, state);
        }

        const widgets = Array.from(canvas.querySelectorAll('[data-dashboard-widget]'))
            .map((widget) => ({
                userActiveWidgetId: parseInt(widget.dataset.userActiveWidgetId || '0', 10),
                widgetId: parseInt(widget.dataset.widgetId || '0', 10),
                offsetTop: parsePixel(widget.style.top),
                offsetLeft: parsePixel(widget.style.left),
                width: Math.round(widget.offsetWidth),
                height: Math.round(widget.offsetHeight),
                orderPriority: parseInt(widget.style.zIndex || '0', 10) || 0,
                title: null,
                intData: parseNullableInteger(widget.dataset.widgetIntData),
                stringData: normalizeWidgetDataValue(widget.dataset.widgetStringData) || null,
                contentScale: normalizeContentScale(widget.dataset.widgetContentScale),
                hideTitlebarWhenViewing: widget.dataset.widgetTitlebarHidden === 'true'
            }))
            .filter((widget) => widget.widgetId > 0);

        // The canvas can change while the requests are under way, so what counts
        // as saved is taken here, together with the payload.
        const saved = {
            signature: getDashboardSignature(canvas, state),
            snapshot: captureDashboardSnapshot(canvas, state),
            addedWidgetIds: Array.from(state.addedWidgetIds),
            removedWidgetIds: Array.from(state.pendingRemovedWidgetIds)
        };

        const result = await postForm(root.dataset.saveUrl, token, {
            widgetsJson: JSON.stringify(widgets)
        });
        applySavedWidgetIds(canvas, result);
        applySavedWidgetIdsToSavedLayout(canvas, state, saved, result);

        // A removal below can fail. The draft must then hold the IDs that the server
        // has given the new widgets, or a restored draft creates them a second time.
        if (saved.removedWidgetIds.length > 0) {
            writeDashboardDraft(root, canvas, state);
        }

        for (const userActiveWidgetId of saved.removedWidgetIds) {
            if (userActiveWidgetId <= 0) {
                continue;
            }

            await postForm(root.dataset.removeUrl, token, { userActiveWidgetId });
        }

        return saved;
    }

    function applySavedWidgetIdsToSavedLayout(canvas, state, saved, result) {
        const createdWidgetIds = new Map();
        (Array.isArray(result?.addedWidgets) ? result.addedWidgets : []).forEach((item) => {
            const temporaryId = parseInt(item.temporaryUserActiveWidgetId || '0', 10);
            const userActiveWidgetId = parseInt(item.userActiveWidgetId || '0', 10);
            if (temporaryId && userActiveWidgetId) {
                createdWidgetIds.set(temporaryId, userActiveWidgetId);
            }
        });
        if (createdWidgetIds.size === 0) {
            return;
        }

        // Reset deletes the added widgets, so it needs their real IDs.
        saved.addedWidgetIds = saved.addedWidgetIds.map((id) => {
            const userActiveWidgetId = createdWidgetIds.get(id);
            if (!userActiveWidgetId) {
                return id;
            }

            state.addedWidgetIds.delete(id);
            state.addedWidgetIds.add(userActiveWidgetId);
            return userActiveWidgetId;
        });

        const layout = JSON.parse(saved.signature);
        layout.widgets.forEach((widget) => {
            widget.userActiveWidgetId = createdWidgetIds.get(widget.userActiveWidgetId) ?? widget.userActiveWidgetId;
        });
        layout.widgets.sort(compareDashboardSignatureWidgets);
        saved.signature = JSON.stringify(layout);

        saved.snapshot.widgets.forEach((widget) => {
            const userActiveWidgetId = createdWidgetIds.get(parseInt(widget.dataset.userActiveWidgetId || '0', 10));
            if (userActiveWidgetId) {
                widget.dataset.userActiveWidgetId = String(userActiveWidgetId);
            }
        });

        // A new widget removed during the request had no ID to remove then; the
        // server has created it since, so the next save has to delete it.
        const canvasIds = new Set(Array.from(canvas.querySelectorAll('[data-dashboard-widget]'))
            .map((widget) => parseInt(widget.dataset.userActiveWidgetId || '0', 10)));
        createdWidgetIds.forEach((userActiveWidgetId) => {
            if (!canvasIds.has(userActiveWidgetId)) {
                state.pendingRemovedWidgetIds.add(userActiveWidgetId);
            }
        });
    }

    async function resetDashboardChanges(root, canvas, token, state, snapshot, nextOrder, onChange = () => {}) {
        const addedIds = Array.from(state.addedWidgetIds);
        for (const userActiveWidgetId of addedIds) {
            if (userActiveWidgetId <= 0) {
                continue;
            }

            await postForm(root.dataset.removeUrl, token, { userActiveWidgetId });
        }

        if (state.alignToGrid !== snapshot.alignToGrid || state.expandedCanvas !== snapshot.expandedCanvas) {
            state.alignToGrid = snapshot.alignToGrid;
            state.expandedCanvas = snapshot.expandedCanvas;
            updateAlignToGridState(root, root.querySelector('[data-dashboard-align-toggle]'), state.alignToGrid);
            updateExpandedCanvasState(root, null, state.expandedCanvas);
            await saveDashboardPreferences(root, token, state);
        }

        restoreDashboardSnapshot(root, canvas, token, state, snapshot, nextOrder, onChange);
        state.pendingRemovedWidgetIds.clear();
        state.addedWidgetIds.clear();
        state.savedSnapshot = captureDashboardSnapshot(canvas, state);
        state.savedSignature = getDashboardSignature(canvas, state);
        updateWidgetSelectionState(root, canvas);
        updateEmptyState(canvas);
        updateCanvasHeight(root, canvas, state);
    }

    function applySavedWidgetIds(canvas, result) {
        const addedWidgets = Array.isArray(result?.addedWidgets)
            ? result.addedWidgets
            : [];

        addedWidgets.forEach((item) => {
            const temporaryId = String(item.temporaryUserActiveWidgetId || '');
            const userActiveWidgetId = String(item.userActiveWidgetId || '');
            if (!temporaryId || !userActiveWidgetId) {
                return;
            }

            const widget = canvas.querySelector(`[data-dashboard-widget][data-user-active-widget-id="${cssEscape(temporaryId)}"]`);
            if (widget) {
                const requests = moduleFragmentRequests.get(widget.closest('[data-dashboard-root]'));
                if (requests?.has(temporaryId)) {
                    // Older snapshots/drafts may still carry the temporary ID.
                    requests.set(userActiveWidgetId, requests.get(temporaryId));
                }
                widget.dataset.userActiveWidgetId = userActiveWidgetId;
            }
        });
    }

    function captureDashboardSnapshot(canvas, state) {
        return {
            alignToGrid: !!state?.alignToGrid,
            expandedCanvas: !!state?.expandedCanvas,
            maxOrder: getMaxOrder(canvas),
            widgets: Array.from(canvas.querySelectorAll('[data-dashboard-widget]'))
                .map((widget) => {
                    const clone = widget.cloneNode(true);
                    clearDashboardBindingMarkers(clone);
                    return clone;
                })
        };
    }

    function restoreDashboardSnapshot(root, canvas, token, state, snapshot, nextOrder, onChange = () => {}) {
        canvas.querySelectorAll('[data-dashboard-widget]').forEach(removeDashboardWidgetElement);

        snapshot.widgets.forEach((savedWidget) => {
            const widget = savedWidget.cloneNode(true);
            clearDashboardBindingMarkers(widget);
            canvas.appendChild(widget);
            initializeModuleFragment(root, widget);
            bindWidget(root, canvas, widget, token, nextOrder, state, onChange);
            bindEntryFavoriteToggles(root, widget, token);
            bindEntryListFilters(widget);
            bindDashboardMusicPlayers(widget);
            bindDashboardNotifications(widget);
        });
    }

    function clearDashboardBindingMarkers(element) {
        // cloneNode copies attributes, but not the listeners or in-flight work
        // they describe. A restored feed and its forms need fresh bindings.
        element.querySelectorAll('[data-dashboard-notification-feed]').forEach((feed) => {
            delete feed.dataset.dashboardNotificationFeedBound;
            delete feed.dataset.notificationLoading;
        });
        element.querySelectorAll('[data-dashboard-notification-form]').forEach((form) => {
            delete form.dataset.dashboardNotificationFormBound;
            delete form.dataset.dashboardNotificationSubmitting;
        });
        element.querySelectorAll('[data-dashboard-entry-favorite-toggle]').forEach((button) => {
            delete button.dataset.dashboardFavoriteBound;
        });
        element.querySelectorAll('[data-widget-settings-toggle]').forEach((button) => {
            delete button.dataset.dashboardWidgetSettingsBound;
        });
        element.querySelectorAll('[data-widget-zoom-toggle]').forEach((button) => {
            delete button.dataset.dashboardWidgetSettingsBound;
        });
        element.querySelectorAll('[data-widget-titlebar-toggle]').forEach((button) => {
            delete button.dataset.dashboardWidgetTitlebarBound;
        });
        element.querySelectorAll('[data-widget-int-data-control]').forEach((control) => {
            delete control.dataset.dashboardWidgetSettingsBound;
        });
        element.querySelectorAll('[data-widget-content-scale-control]').forEach((control) => {
            delete control.dataset.dashboardWidgetSettingsBound;
        });
        element.querySelectorAll('[data-widget-entry-filter-control]').forEach((control) => {
            delete control.dataset.dashboardWidgetSettingsBound;
        });
        element.querySelectorAll('[data-widget-preset-zoom-control]').forEach((control) => {
            delete control.dataset.dashboardWidgetSettingsBound;
        });
        element.querySelectorAll('[data-blank-widget-style-control]').forEach((control) => {
            delete control.dataset.dashboardWidgetSettingsBound;
        });
        element.querySelectorAll('[data-dashboard-entry-filter]').forEach((input) => {
            delete input.dataset.dashboardEntryFilterBound;
        });
        element.querySelectorAll('[data-blank-widget]').forEach((blank) => {
            delete blank.dataset.blankWidgetRuntimeBound;
        });
        element.querySelectorAll('[data-blank-widget-admin]').forEach((panel) => {
            delete panel.dataset.blankWidgetAdminBound;
        });
        getDashboardMusicPlayers(element).forEach((player) => {
            delete player.dataset.dashboardMusicBound;
        });
    }

    function getDashboardMusicPlayers(scope) {
        if (!scope) {
            return [];
        }

        const players = scope.matches?.('[data-dashboard-music-player]') ? [scope] : [];
        scope.querySelectorAll?.('[data-dashboard-music-player]').forEach((player) => {
            if (!players.includes(player)) {
                players.push(player);
            }
        });

        return players;
    }

    async function saveDashboardPreferences(root, token, state) {
        await postForm(root.dataset.preferenceUrl, token, {
            alignToGrid: !!state.alignToGrid,
            expandedCanvas: !!state.expandedCanvas,
            refreshIntervalSeconds: parseRefreshIntervalSeconds(state.refreshIntervalSeconds)
        });
    }

    function updateExpandedCanvasState(root, expandedToggle, enabled) {
        root.dataset.expandedCanvas = enabled ? 'true' : 'false';
        root.classList.toggle('is-expanded-canvas', enabled);
        root.closest('.content-shell')?.classList.toggle('content-shell--expanded-dashboard', enabled);
        if (expandedToggle) {
            expandedToggle.checked = enabled;
        }
    }

    async function postForm(url, token, values) {
        if (!url) {
            return null;
        }

        const body = new FormData();
        if (token) {
            body.append('__RequestVerificationToken', token);
        }

        Object.entries(values).forEach(([key, value]) => {
            body.append(key, value == null ? '' : String(value));
        });

        let response;
        try {
            response = await fetch(url, {
                method: 'POST',
                body,
                credentials: 'same-origin',
                headers: {
                    'X-Requested-With': 'XMLHttpRequest'
                }
            });
        } catch (error) {
            throw createDashboardRequestError('network', 'Dashboard request could not reach the server.', 0, error);
        }

        if (response.status === 401 || response.status === 403 || isDashboardLoginRedirect(response)) {
            throw createDashboardRequestError('auth', `Dashboard request failed with status ${response.status}.`, response.status);
        }

        if (!response.ok) {
            throw createDashboardRequestError('server', `Dashboard request failed with status ${response.status}.`, response.status);
        }

        return response.headers.get('content-type')?.includes('application/json')
            ? response.json()
            : null;
    }

    async function postFormData(url, token, body) {
        if (!url) {
            return null;
        }

        if (token) {
            body.append('__RequestVerificationToken', token);
        }

        let response;
        try {
            response = await fetch(url, {
                method: 'POST',
                body,
                credentials: 'same-origin',
                headers: {
                    'X-Requested-With': 'XMLHttpRequest'
                }
            });
        } catch (error) {
            throw createDashboardRequestError('network', 'Dashboard request could not reach the server.', 0, error);
        }

        if (response.status === 401 || response.status === 403 || isDashboardLoginRedirect(response)) {
            throw createDashboardRequestError('auth', `Dashboard request failed with status ${response.status}.`, response.status);
        }

        if (!response.ok) {
            const payload = response.headers.get('content-type')?.includes('application/json')
                ? await response.json().catch(() => null)
                : null;
            throw createDashboardRequestError('server', payload?.message || `Dashboard request failed with status ${response.status}.`, response.status);
        }

        return response.headers.get('content-type')?.includes('application/json')
            ? response.json()
            : null;
    }

    function isDashboardLoginRedirect(response) {
        const url = (response?.url || '').toLowerCase();
        return (response?.redirected && url.includes('/login'))
            || url.includes('/auth/login');
    }

    function createDashboardRequestError(kind, message, status, cause) {
        const error = new Error(message);
        error.ompKind = kind;
        error.status = status;
        if (cause) {
            error.cause = cause;
        }

        return error;
    }

    function createWidgetElement(root, widget) {
        const element = document.createElement('article');
        element.className = 'dashboard-widget';
        element.dataset.dashboardWidget = '';
        element.dataset.userActiveWidgetId = String(widget.userActiveWidgetId);
        element.dataset.widgetId = String(widget.widgetId);
        element.dataset.widgetType = widget.widgetType || '';
        element.dataset.widgetPayload = widget.payload || '';
        element.dataset.widgetIntData = normalizeWidgetDataValue(widget.intData);
        element.dataset.widgetStringData = normalizeWidgetDataValue(widget.stringData);
        element.dataset.widgetContentScale = String(normalizeContentScale(widget.contentScale));
        element.dataset.widgetColumns = isColumnCountWidgetPayload(element.dataset.widgetPayload)
            ? String(normalizeColumnCount(widget.intData))
            : '';
        element.dataset.widgetPresetZoom = '';
        element.dataset.widgetTitlebarHidden = widget.hideTitlebarWhenViewing === true ? 'true' : 'false';
        element.style.top = `${widget.offsetTop || 0}px`;
        element.style.left = `${widget.offsetLeft || 0}px`;
        element.style.width = `${widget.width || 320}px`;
        element.style.height = `${widget.height || 192}px`;
        element.style.zIndex = `${widget.orderPriority || 10}`;

        if (widget.title) {
            const titlebar = document.createElement('div');
            titlebar.className = 'dashboard-widget__titlebar';
            titlebar.dataset.widgetTitlebar = '';
            titlebar.textContent = widget.title;
            element.appendChild(titlebar);
        }

        const body = document.createElement('div');
        body.className = 'dashboard-widget__body';
        const content = document.createElement('div');
        content.className = 'dashboard-widget__content';
        content.dataset.widgetContent = '';
        const scaleTarget = document.createElement('div');
        scaleTarget.className = 'dashboard-widget__content-scale-target';
        scaleTarget.dataset.widgetContentScaleTarget = '';
        scaleTarget.appendChild(isModuleFragmentWidgetType(widget.widgetType)
            ? createModuleFragmentPlaceholder(root)
            : createWidgetBodyContent(root, widget.payload));
        content.appendChild(scaleTarget);
        body.appendChild(content);
        element.appendChild(body);

        const remove = document.createElement('button');
        remove.type = 'button';
        remove.className = 'dashboard-widget__remove';
        remove.dataset.widgetRemove = '';
        remove.title = root.dataset.removeLabel || 'Remove widget';
        remove.setAttribute('aria-label', root.dataset.removeLabel || 'Remove widget');
        const removeIcon = document.createElement('span');
        removeIcon.className = 'dashboard-widget__remove-icon';
        removeIcon.setAttribute('aria-hidden', 'true');
        remove.appendChild(removeIcon);
        element.appendChild(remove);

        if (widget.title) {
            const titlebarToggle = document.createElement('button');
            titlebarToggle.type = 'button';
            titlebarToggle.className = 'dashboard-widget__titlebar-toggle';
            titlebarToggle.dataset.widgetTitlebarToggle = '';
            titlebarToggle.title = root.dataset.titlebarToggleLabel || 'Hide title bar outside edit mode';
            titlebarToggle.setAttribute('aria-label', root.dataset.titlebarToggleLabel || 'Hide title bar outside edit mode');
            titlebarToggle.setAttribute('aria-pressed', element.dataset.widgetTitlebarHidden === 'true' ? 'true' : 'false');
            const titlebarIcon = document.createElement('span');
            titlebarIcon.className = 'dashboard-widget__titlebar-toggle-icon';
            titlebarIcon.setAttribute('aria-hidden', 'true');
            titlebarToggle.appendChild(titlebarIcon);
            element.appendChild(titlebarToggle);
        }

        const settings = createWidgetSettingsControls(root, widget);
        if (settings) {
            if (settings.zoomToggle && settings.zoomPanel) {
                element.appendChild(settings.zoomToggle);
                element.appendChild(settings.zoomPanel);
            }

            if (settings.toggle && settings.panel) {
                element.appendChild(settings.toggle);
                element.appendChild(settings.panel);
            }
        }

        const resize = document.createElement('span');
        resize.className = 'dashboard-widget__resize';
        resize.dataset.widgetResize = '';
        resize.setAttribute('aria-hidden', 'true');
        element.appendChild(resize);

        applyWidgetSettings(element);
        return element;
    }

    function createWidgetSettingsControls(root, widget) {
        const zoomLabel = root.dataset.contentScaleLabel || 'Zoom';
        const zoomToggle = createWidgetPanelToggle(
            'dashboard-widget__zoom-toggle',
            'data-widget-zoom-toggle',
            'dashboard-widget__zoom-icon',
            zoomLabel);

        const zoomPanel = document.createElement('div');
        zoomPanel.className = 'dashboard-widget__zoom-panel';
        zoomPanel.dataset.widgetZoomPanel = '';
        zoomPanel.hidden = true;
        zoomPanel.appendChild(isPresetZoomWidgetPayload(widget.payload)
            ? createPresetZoomField(root, widget)
            : createContentScaleField(root, widget.contentScale));

        const settingFields = [];

        if (isColumnCountWidgetPayload(widget.payload)) {
            settingFields.push(createSelectField(
                root.dataset.columnCountLabel || 'Column count',
                [
                    ['1', root.dataset.oneColumnLabel || '1 column'],
                    ['2', root.dataset.twoColumnsLabel || '2 columns'],
                    ['3', root.dataset.threeColumnsLabel || '3 columns'],
                    ['4', root.dataset.fourColumnsLabel || '4 columns'],
                    ['5', root.dataset.fiveColumnsLabel || '5 columns']
                ],
                String(normalizeColumnCount(widget.intData)),
                (select) => {
                    select.dataset.widgetIntDataControl = '';
                }));
            if (isMainModuleFilterWidgetPayload(widget.payload)) {
                settingFields.push(createSelectField(
                    root.dataset.entryFilterModeLabel || 'Entry filter',
                    [
                        ['', root.dataset.entryFilterAllLabel || 'Show all entries'],
                        ['main-only', root.dataset.entryFilterMainOnlyLabel || 'Top-level entries only']
                    ],
                    normalizeMainModuleFilterValue(widget.stringData),
                    (select) => {
                        select.dataset.widgetEntryFilterControl = '';
                    }));
            }
        } else if (widget.payload === 'weekday-date') {
            settingFields.push(createSelectField(
                root.dataset.weekNumberLabel || 'Week number',
                [
                    ['0', root.dataset.showWeekNumberLabel || 'Show week number'],
                    ['1', root.dataset.hideWeekNumberLabel || 'Hide week number']
                ],
                parseNullableInteger(widget.intData) === 1 ? '1' : '0',
                (select) => {
                    select.dataset.widgetIntDataControl = '';
                }));
        } else if (isBlankWidgetPayload(widget.payload)) {
            settingFields.push(createBlankWidgetStyleField(root, widget));
        }

        if (settingFields.length === 0) {
            return { zoomToggle, zoomPanel };
        }

        const label = root.dataset.widgetSettingsLabel || 'Widget settings';
        const toggle = createWidgetPanelToggle(
            'dashboard-widget__settings-toggle',
            'data-widget-settings-toggle',
            'dashboard-widget__settings-icon',
            label);

        const panel = document.createElement('div');
        panel.className = 'dashboard-widget__settings-panel';
        panel.dataset.widgetSettingsPanel = '';
        panel.hidden = true;
        settingFields.forEach((field) => panel.appendChild(field));

        return { zoomToggle, zoomPanel, toggle, panel };
    }

    function createWidgetPanelToggle(className, dataAttributeName, iconClassName, label) {
        const toggle = document.createElement('button');
        toggle.type = 'button';
        toggle.className = className;
        toggle.setAttribute(dataAttributeName, '');
        toggle.title = label;
        toggle.setAttribute('aria-label', label);
        toggle.setAttribute('aria-expanded', 'false');

        const icon = document.createElement('span');
        icon.className = iconClassName;
        icon.setAttribute('aria-hidden', 'true');
        toggle.appendChild(icon);
        return toggle;
    }

    function createPresetZoomField(root, widget) {
        const element = {
            dataset: {
                widgetPayload: widget?.payload || '',
                widgetStringData: normalizeWidgetDataValue(widget?.stringData),
                widgetIntData: normalizeWidgetDataValue(widget?.intData)
            }
        };
        return createSelectField(
            root.dataset.contentScaleLabel || 'Zoom',
            [
                ['small', root.dataset.smallLabel || 'Small'],
                ['default', root.dataset.defaultLabel || 'Default'],
                ['large', root.dataset.largeLabel || 'Large']
            ],
            getWidgetPresetZoom(element),
            (select) => {
                select.dataset.widgetPresetZoomControl = '';
            });
    }

    function createContentScaleField(root, value) {
        const normalizedValue = normalizeContentScale(value);
        const field = document.createElement('div');
        field.className = 'dashboard-widget__settings-field';

        const text = document.createElement('span');
        text.textContent = root.dataset.contentScaleLabel || 'Zoom';
        field.appendChild(text);

        const control = document.createElement('div');
        control.className = 'dashboard-widget__zoom-control';
        control.dataset.widgetContentScaleControl = '';

        const range = document.createElement('input');
        range.type = 'range';
        range.min = '25';
        range.max = '200';
        range.value = String(normalizedValue);
        range.dataset.widgetContentScaleRange = '';
        range.setAttribute('aria-label', root.dataset.contentScaleLabel || 'Zoom');
        control.appendChild(range);

        const valueWrap = document.createElement('div');
        valueWrap.className = 'dashboard-widget__zoom-value';

        const input = document.createElement('input');
        input.type = 'number';
        input.min = '25';
        input.max = '200';
        input.value = String(normalizedValue);
        input.dataset.widgetContentScaleInput = '';
        input.setAttribute('aria-label', root.dataset.contentScaleValueLabel || 'Zoom value');
        valueWrap.appendChild(input);

        const suffix = document.createElement('span');
        suffix.textContent = '%';
        valueWrap.appendChild(suffix);
        control.appendChild(valueWrap);

        const reset = document.createElement('button');
        reset.type = 'button';
        reset.className = 'btn-link';
        reset.dataset.widgetContentScaleReset = '';
        reset.textContent = root.dataset.contentScaleResetLabel || 'Reset zoom';
        control.appendChild(reset);

        field.appendChild(control);
        return field;
    }

    function createSelectField(labelText, options, selectedValue, configureSelect) {
        const fieldLabel = document.createElement('label');
        const text = document.createElement('span');
        text.textContent = labelText;
        const select = document.createElement('select');
        if (configureSelect) {
            configureSelect(select);
        }

        options.forEach(([value, optionText]) => {
            const option = document.createElement('option');
            option.value = value;
            option.textContent = optionText;
            select.appendChild(option);
        });
        select.value = selectedValue;

        fieldLabel.appendChild(text);
        fieldLabel.appendChild(select);
        return fieldLabel;
    }

    function createBlankWidgetStyleField(root, widget) {
        const imageId = normalizeBlankWidgetImageId(widget?.stringData);
        const selected = imageId > 0
            ? `image:${imageId}`
            : `static:${normalizeBlankWidgetVariant(widget?.intData)}`;
        return createSelectField(
            root.dataset.blankWidgetStyleLabel || 'Blank widget style',
            [
                ['static:0', root.dataset.blankWidgetDefaultLabel || 'Default'],
                ['static:1', root.dataset.blankWidgetOneLabel || 'Variant 1'],
                ['static:2', root.dataset.blankWidgetTwoLabel || 'Variant 2']
            ],
            selected,
            (select) => {
                select.dataset.blankWidgetStyleControl = '';
            });
    }

    function createBlankWidgetAdminControls(root) {
        // Draft widgets have no persisted ID; keep their panel IDs distinct from Razor's IDs.
        const idPrefix = `blank-widget-draft-${++nextBlankWidgetAdminId}`;
        const panel = document.createElement('div');
        panel.className = 'dashboard-widget__blank-admin';
        panel.dataset.blankWidgetAdmin = '';
        panel.hidden = true;

        const header = document.createElement('div');
        header.className = 'dashboard-widget__blank-admin-header';
        const title = document.createElement('strong');
        title.textContent = root.dataset.blankWidgetImageLibraryLabel || 'Image library';
        const close = document.createElement('button');
        close.type = 'button';
        close.className = 'dashboard-widget__blank-admin-close';
        close.dataset.blankWidgetAdminClose = '';
        close.setAttribute('aria-label', root.dataset.closeLabel || 'Close');
        header.append(title, close);
        panel.appendChild(header);

        const tabs = document.createElement('div');
        tabs.className = 'dashboard-widget__blank-admin-tabs';
        tabs.setAttribute('role', 'tablist');
        tabs.setAttribute('aria-label', root.dataset.blankWidgetImageLibraryLabel || 'Image library');
        const imageTab = document.createElement('button');
        imageTab.type = 'button';
        imageTab.className = 'is-active';
        imageTab.dataset.blankWidgetAdminTab = 'image';
        imageTab.id = `${idPrefix}-image-tab`;
        imageTab.setAttribute('aria-controls', `${idPrefix}-image-pane`);
        imageTab.setAttribute('role', 'tab');
        imageTab.setAttribute('aria-selected', 'true');
        imageTab.textContent = root.dataset.blankWidgetSingleImageLabel || 'Single image';
        const zipTab = document.createElement('button');
        zipTab.type = 'button';
        zipTab.dataset.blankWidgetAdminTab = 'zip';
        zipTab.id = `${idPrefix}-zip-tab`;
        zipTab.setAttribute('aria-controls', `${idPrefix}-zip-pane`);
        zipTab.setAttribute('role', 'tab');
        zipTab.setAttribute('aria-selected', 'false');
        zipTab.textContent = root.dataset.blankWidgetZipPackageLabel || 'ZIP package';
        tabs.append(imageTab, zipTab);
        panel.appendChild(tabs);

        const imagePane = document.createElement('div');
        imagePane.className = 'dashboard-widget__blank-admin-pane';
        imagePane.dataset.blankWidgetAdminPane = 'image';
        imagePane.id = `${idPrefix}-image-pane`;
        imagePane.setAttribute('role', 'tabpanel');
        imagePane.setAttribute('aria-labelledby', imageTab.id);
        const fileLabel = document.createElement('label');
        const fileText = document.createElement('span');
        fileText.textContent = root.dataset.blankWidgetImageFileLabel || 'Image or GIF file';
        const file = document.createElement('input');
        file.type = 'file';
        file.accept = 'image/gif,image/png,image/jpeg,.gif,.png,.jpg,.jpeg';
        file.dataset.blankWidgetFile = '';
        fileLabel.append(fileText, file);
        imagePane.appendChild(fileLabel);

        const displayNameLabel = document.createElement('label');
        const displayNameText = document.createElement('span');
        displayNameText.textContent = root.dataset.blankWidgetDisplayNameLabel || 'Display name';
        const displayName = document.createElement('input');
        displayName.type = 'text';
        displayName.maxLength = 200;
        displayName.dataset.blankWidgetDisplayName = '';
        displayNameLabel.append(displayNameText, displayName);
        imagePane.appendChild(displayNameLabel);

        const actions = document.createElement('div');
        actions.className = 'dashboard-widget__blank-admin-actions';
        const upload = document.createElement('button');
        upload.type = 'button';
        upload.className = 'btn btn-primary';
        upload.dataset.blankWidgetUpload = '';
        upload.textContent = root.dataset.blankWidgetUploadLabel || 'Upload image';
        actions.appendChild(upload);
        imagePane.appendChild(actions);
        panel.appendChild(imagePane);

        const zipPane = document.createElement('div');
        zipPane.className = 'dashboard-widget__blank-admin-pane';
        zipPane.dataset.blankWidgetAdminPane = 'zip';
        zipPane.id = `${idPrefix}-zip-pane`;
        zipPane.setAttribute('role', 'tabpanel');
        zipPane.setAttribute('aria-labelledby', zipTab.id);
        zipPane.hidden = true;
        const zipLabel = document.createElement('label');
        const zipText = document.createElement('span');
        zipText.textContent = root.dataset.blankWidgetZipPackageLabel || 'ZIP package';
        const zip = document.createElement('input');
        zip.type = 'file';
        zip.accept = '.zip,application/zip';
        zip.dataset.blankWidgetZip = '';
        zipLabel.append(zipText, zip);
        zipPane.appendChild(zipLabel);
        const zipActions = document.createElement('div');
        zipActions.className = 'dashboard-widget__blank-admin-actions';
        const zipUpload = document.createElement('button');
        zipUpload.type = 'button';
        zipUpload.className = 'btn btn-primary';
        zipUpload.dataset.blankWidgetZipUpload = '';
        zipUpload.textContent = root.dataset.blankWidgetImportZipLabel || 'Import ZIP';
        zipActions.appendChild(zipUpload);
        zipPane.appendChild(zipActions);
        panel.appendChild(zipPane);

        const status = document.createElement('div');
        status.className = 'dashboard-widget__blank-admin-status';
        status.dataset.blankWidgetStatus = '';
        panel.appendChild(status);
        return panel;
    }

    function createWidgetBodyContent(root, payload) {
        const template = payload
            ? root.querySelector(`[data-dashboard-widget-template="${cssEscape(payload)}"]`)
            : null;
        if (template?.content?.firstElementChild) {
            const clone = template.content.firstElementChild.cloneNode(true);
            clone.querySelectorAll('[data-dashboard-entry-favorite-toggle]').forEach((button) => {
                delete button.dataset.dashboardFavoriteBound;
            });
            return clone;
        }

        const blank = document.createElement('div');
        blank.className = 'dashboard-widget__blank';
        blank.dataset.blankWidget = '';
        return blank;
    }

    // Lets go of what a music player holds (webamp, its observers, its layout
    // subscription): for a widget that leaves the dashboard, and for the picker's
    // preview when it shows something else or closes.
    function disposeDashboardMusicPlayers(scope) {
        getDashboardMusicPlayers(scope).forEach((player) => {
            try { player.__ompWebampResizeObserver?.disconnect(); } catch { /* best effort */ }
            try { player.__ompWebampLinkObserver?.disconnect(); } catch { /* best effort */ }
            try { player.__ompWebampBodyObserver?.disconnect(); } catch { /* best effort */ }
            try { player.__ompWebampLayoutUnsubscribe?.(); } catch { /* best effort */ }
            try { player.__ompWebamp?.dispose?.(); } catch { /* webamp's own dispose is best effort */ }
        });
        revokeDashboardMusicPlayerObjectUrls(scope);
    }

    function removeDashboardWidgetElement(widget) {
        closeDashboardWidgetPopupForWidget(widget);
        disposeDashboardMusicPlayers(widget);
        revokeBlankWidgetObjectUrls(widget);
        widget.remove();
    }

    function bringToFront(widget, order) {
        widget.style.zIndex = String(order);
    }

    function getMaxOrder(canvas) {
        return Array.from(canvas.querySelectorAll('[data-dashboard-widget]'))
            .reduce((max, widget) => Math.max(max, parseInt(widget.style.zIndex || '0', 10) || 0), 0);
    }

    function getNextWidgetOffset(canvas, state) {
        const widgetCount = canvas.querySelectorAll('[data-dashboard-widget]').length;
        const offset = Math.min(32 + (widgetCount % 8) * 32, 256);
        return snapIfNeeded(offset, state);
    }

    function parsePixel(value) {
        return Math.max(0, Math.round(parseFloat(value || '0') || 0));
    }

    function updateEmptyState(canvas) {
        const empty = canvas.querySelector('[data-dashboard-empty]');
        if (!empty) {
            return;
        }

        empty.classList.toggle('is-hidden', canvas.querySelectorAll('[data-dashboard-widget]').length > 0);
    }

    function closePicker(picker) {
        if (!picker) {
            return;
        }

        const preview = picker.querySelector('[data-widget-picker-preview]');
        if (preview) {
            widgetPickerPreviewSequence += 1;
            clearWidgetPickerPreview(preview);
        }
        if (typeof picker.close === 'function') {
            picker.close();
        } else {
            picker.removeAttribute('open');
        }

        document.body.classList.remove('dashboard-widget-picker-open');
    }

    function openWidgetPicker(picker) {
        if (!picker) {
            return;
        }

        if (typeof picker.showModal === 'function') {
            picker.showModal();
        } else {
            picker.setAttribute('open', '');
        }

        document.body.classList.add('dashboard-widget-picker-open');
        resetWidgetPickerFilter(picker);
        clearWidgetPickerSelection(picker);
        syncWidgetPickerCompactMode(picker);
        window.requestAnimationFrame(() => {
            syncWidgetPickerCompactMode(picker);
            picker.querySelector('[data-widget-picker-filter]')?.focus();
        });
    }

    function bindWidgetPickerCompactToggle(picker) {
        const toggle = picker?.querySelector('[data-widget-picker-compact-toggle]');
        if (!toggle || toggle.dataset.dashboardWidgetPickerCompactBound === 'true') {
            return;
        }

        toggle.dataset.dashboardWidgetPickerCompactBound = 'true';
        toggle.addEventListener('click', () => {
            if (picker.classList.contains('is-auto-compact')) {
                return;
            }

            picker.dataset.manualCompact = picker.dataset.manualCompact === 'true' ? 'false' : 'true';
            syncWidgetPickerCompactMode(picker);
            // The detailed view shows the preview again: render the selected
            // widget's, which the compact view did not build.
            if (!picker.classList.contains('is-compact')) {
                const option = getSelectedWidgetPickerOption(picker);
                if (option) {
                    renderWidgetPickerPreview(picker.closest('[data-dashboard-root]'), picker, option);
                }
            }
        });
        syncWidgetPickerCompactMode(picker);
    }

    function syncWidgetPickerCompactMode(picker) {
        if (!picker) {
            return;
        }

        const autoCompact = window.matchMedia('(max-width: 860px)').matches;
        const manualCompact = picker.dataset.manualCompact === 'true';
        const isCompact = autoCompact || manualCompact;
        const toggle = picker.querySelector('[data-widget-picker-compact-toggle]');

        picker.classList.toggle('is-auto-compact', autoCompact);
        picker.classList.toggle('is-compact', isCompact);

        if (toggle) {
            toggle.disabled = autoCompact;
            toggle.setAttribute('aria-pressed', manualCompact ? 'true' : 'false');
            toggle.textContent = isCompact
                ? (toggle.dataset.detailedLabel || 'Detailed view')
                : (toggle.dataset.compactLabel || 'Compact view');
        }
    }

    function clearWidgetPickerSelection(picker) {
        picker?.querySelectorAll('[data-widget-option]').forEach((option) => {
            option.classList.remove('is-selected');
            option.setAttribute('aria-selected', 'false');
        });

        const addButton = picker?.querySelector('[data-widget-picker-add]');
        if (addButton) {
            addButton.disabled = true;
        }

        const title = picker?.querySelector('[data-widget-picker-detail-title]');
        if (title) {
            title.textContent = title.closest('.dashboard-widget-picker__details')?.querySelector('.dashboard-widget-picker__eyebrow')?.textContent
                || 'Select a widget';
        }

        const meta = picker?.querySelector('[data-widget-picker-detail-meta]');
        if (meta) {
            meta.textContent = '';
            meta.hidden = true;
        }

        const description = picker?.querySelector('[data-widget-picker-detail-description]');
        const preview = picker?.querySelector('[data-widget-picker-preview]');
        const emptyLabel = preview?.dataset.emptyLabel || 'Select a widget for details and preview.';
        if (description) {
            description.textContent = emptyLabel;
        }

        if (preview) {
            widgetPickerPreviewSequence += 1;
            clearWidgetPickerPreview(preview);
            preview.appendChild(createWidgetPickerEmptyPreview(emptyLabel));
        }
    }

    function getSelectedWidgetPickerOption(picker) {
        const selected = picker?.querySelector('[data-widget-option].is-selected:not([hidden])');
        return selected instanceof HTMLElement ? selected : null;
    }

    function selectWidgetPickerOption(root, picker, option) {
        if (!picker || !option || option.hidden) {
            return;
        }

        picker.querySelectorAll('[data-widget-option]').forEach((item) => {
            const isSelected = item === option;
            item.classList.toggle('is-selected', isSelected);
            item.setAttribute('aria-selected', isSelected ? 'true' : 'false');
        });

        const addButton = picker.querySelector('[data-widget-picker-add]');
        if (addButton) {
            addButton.disabled = false;
        }

        const title = picker.querySelector('[data-widget-picker-detail-title]');
        if (title) {
            title.textContent = option.dataset.widgetTitle || '';
        }

        const metaParts = [
            option.dataset.widgetModuleKey,
            option.dataset.widgetAuthor
        ].filter((value) => String(value || '').trim().length > 0);
        const meta = picker.querySelector('[data-widget-picker-detail-meta]');
        if (meta) {
            meta.textContent = metaParts.join(' / ');
            meta.hidden = metaParts.length === 0;
        }

        const description = picker.querySelector('[data-widget-picker-detail-description]');
        if (description) {
            description.textContent = option.dataset.widgetDescription
                || picker.dataset.noDescriptionLabel
                || 'No description available.';
        }

        renderWidgetPickerPreview(root, picker, option);
    }

    // The preview shows the widget as it will be on the dashboard: a module
    // fragment is fetched from its module (through the same endpoint the
    // dashboard uses), and a portal widget's template is brought to life the
    // way a new widget is, so a music player plays its real skin rather than
    // its fallback markup. Whatever the preview held before is let go of first.
    let widgetPickerPreviewSequence = 0;

    function clearWidgetPickerPreview(preview) {
        disposeDashboardMusicPlayers(preview);
        preview.replaceChildren();
    }

    function renderWidgetPickerPreview(root, picker, option) {
        const preview = picker?.querySelector('[data-widget-picker-preview]');
        if (!preview) {
            return;
        }

        const sequence = ++widgetPickerPreviewSequence;
        clearWidgetPickerPreview(preview);
        // In the compact view the preview is not shown: nothing is fetched or
        // built for it (a player built while hidden would measure as nothing),
        // and the switch back to the detailed view renders it then.
        if (picker.classList.contains('is-compact') || !option) {
            return;
        }
        try {
            const scaleTarget = document.createElement('div');
            scaleTarget.className = 'dashboard-widget-picker__preview-scale-target dashboard-widget__content-scale-target';
            scaleTarget.dataset.widgetContentScaleTarget = '';
            scaleTarget.dataset.widgetPreview = '';
            if (isModuleFragmentWidgetType(option?.dataset?.widgetType)) {
                scaleTarget.appendChild(createModuleFragmentPlaceholder(root));
                preview.appendChild(scaleTarget);
                loadModuleFragmentPreview(root, preview, scaleTarget, option.dataset.widgetId, sequence);
                return;
            }
            scaleTarget.appendChild(createWidgetBodyContent(root, option?.dataset?.widgetPayload || ''));
            preview.appendChild(scaleTarget);
            bindDashboardMusicPlayers(scaleTarget);
        } catch {
            preview.replaceChildren(createWidgetPickerEmptyPreview(preview.dataset.unavailableLabel || 'Preview unavailable'));
        }
    }

    async function loadModuleFragmentPreview(root, preview, scaleTarget, widgetId, sequence) {
        const pending = scaleTarget.querySelector('[data-module-fragment]');
        const stale = () => sequence !== widgetPickerPreviewSequence || !preview.contains(scaleTarget);
        if (!pending || !widgetId || !root.dataset.moduleFragmentUrl) {
            if (pending) {
                showModuleFragmentUnavailable(root, pending);
            }
            return;
        }
        const controller = new AbortController();
        const timer = window.setTimeout(() => controller.abort(), moduleFragmentTimeoutMilliseconds);
        try {
            const url = new URL(root.dataset.moduleFragmentUrl, window.location.href);
            url.searchParams.set('widgetId', String(widgetId));
            // The fragment is asked for at the width it lays out in (the preview's
            // scale is visual only), so the mode the module suggests matches the
            // container queries.
            url.searchParams.set('width', String(Math.max(0, preview.clientWidth - 32) || 0));
            const response = await fetch(url.toString(), {
                credentials: 'same-origin',
                signal: controller.signal,
                headers: { Accept: 'text/html' }
            });
            if (stale()) {
                return;
            }
            if (!response.ok || isDashboardLoginRedirect(response)) {
                showModuleFragmentUnavailable(root, pending);
                return;
            }
            const template = document.createElement('template');
            template.innerHTML = await response.text();
            const loaded = template.content.querySelector('[data-module-fragment]');
            if (stale()) {
                return;
            }
            if (!loaded || loaded.classList.contains('is-loading')) {
                showModuleFragmentUnavailable(root, pending);
                return;
            }
            pending.replaceWith(loaded);
        } catch {
            if (!stale()) {
                showModuleFragmentUnavailable(root, pending);
            }
        } finally {
            window.clearTimeout(timer);
        }
    }

    function createWidgetPickerEmptyPreview(text) {
        const empty = document.createElement('div');
        empty.className = 'dashboard-widget-picker__preview-empty';
        empty.textContent = text;
        return empty;
    }

    function bindWidgetPickerFilter(picker) {
        const input = picker?.querySelector('[data-widget-picker-filter]');
        const moduleSelect = picker?.querySelector('[data-widget-picker-module-filter]');
        const authorSelect = picker?.querySelector('[data-widget-picker-author-filter]');
        if (!picker || picker.dataset.dashboardWidgetPickerFilterBound === 'true' || (!input && !moduleSelect && !authorSelect)) {
            return;
        }

        picker.dataset.dashboardWidgetPickerFilterBound = 'true';
        input?.addEventListener('input', () => applyWidgetPickerFilter(picker));
        input?.addEventListener('search', () => applyWidgetPickerFilter(picker));
        input?.addEventListener('keyup', () => applyWidgetPickerFilter(picker));
        moduleSelect?.addEventListener('change', () => applyWidgetPickerFilter(picker));
        authorSelect?.addEventListener('change', () => applyWidgetPickerFilter(picker));
        applyWidgetPickerFilter(picker);
    }

    function resetWidgetPickerFilter(picker) {
        const input = picker?.querySelector('[data-widget-picker-filter]');
        const moduleSelect = picker?.querySelector('[data-widget-picker-module-filter]');
        const authorSelect = picker?.querySelector('[data-widget-picker-author-filter]');
        if (input) {
            input.value = '';
        }

        if (moduleSelect) {
            moduleSelect.value = '';
        }

        if (authorSelect) {
            authorSelect.value = '';
        }

        applyWidgetPickerFilter(picker);
    }

    function applyWidgetPickerFilter(picker) {
        const input = picker?.querySelector('[data-widget-picker-filter]');
        const moduleSelect = picker?.querySelector('[data-widget-picker-module-filter]');
        const authorSelect = picker?.querySelector('[data-widget-picker-author-filter]');
        const query = normalizeSearchText(input?.value || '');
        const moduleFilter = normalizeSearchText(moduleSelect?.value || '');
        const authorFilter = normalizeSearchText(authorSelect?.value || '');
        const options = Array.from(picker?.querySelectorAll('[data-widget-option]') || []);
        let visibleCount = 0;

        options.forEach((option) => {
            const titleMatches = query.length === 0 || getWidgetPickerOptionSearchText(option).includes(query);
            const moduleMatches = moduleFilter.length === 0 || normalizeSearchText(option?.dataset?.widgetModuleKey || '') === moduleFilter;
            const authorMatches = authorFilter.length === 0 || normalizeSearchText(option?.dataset?.widgetAuthor || '') === authorFilter;
            const isVisible = titleMatches && moduleMatches && authorMatches;
            option.hidden = !isVisible;
            option.classList.toggle('is-filter-hidden', !isVisible);
            option.setAttribute('aria-hidden', isVisible ? 'false' : 'true');
            option.tabIndex = isVisible ? 0 : -1;
            if (isVisible) {
                visibleCount += 1;
            }
        });

        const empty = picker?.querySelector('[data-widget-picker-empty]');
        if (empty) {
            const hasActiveFilter = query.length > 0 || moduleFilter.length > 0 || authorFilter.length > 0;
            empty.hidden = !hasActiveFilter || visibleCount > 0 || options.length === 0;
        }

        const selected = getSelectedWidgetPickerOption(picker);
        if (selected && selected.hidden) {
            clearWidgetPickerSelection(picker);
        }
    }

    function getWidgetPickerOptionSearchText(option) {
        return normalizeSearchText([
            option?.dataset?.widgetSearchText,
            option?.dataset?.widgetTitle
        ].filter(Boolean).join(' '));
    }

    function cssEscape(value) {
        if (window.CSS?.escape) {
            return window.CSS.escape(value);
        }

        // Prefer the native CSS.escape API. This spec-style fallback is kept for
        // older embedded browsers because dashboard ids are interpolated into selectors.
        const text = String(value);
        const length = text.length;
        const firstCodeUnit = text.charCodeAt(0);
        let result = '';

        for (let index = 0; index < length; index += 1) {
            const character = text.charAt(index);
            const codeUnit = text.charCodeAt(index);

            if (codeUnit === 0) {
                result += '\uFFFD';
                continue;
            }

            const isControlCharacter = (codeUnit >= 1 && codeUnit <= 31) || codeUnit === 127;
            const isInitialDigit = index === 0 && codeUnit >= 48 && codeUnit <= 57;
            const isSecondDigitAfterHyphen = index === 1
                && codeUnit >= 48
                && codeUnit <= 57
                && firstCodeUnit === 45;

            if (isControlCharacter || isInitialDigit || isSecondDigitAfterHyphen) {
                result += `\\${codeUnit.toString(16)} `;
                continue;
            }

            if (index === 0 && codeUnit === 45 && length === 1) {
                result += '\\-';
                continue;
            }

            if (codeUnit >= 128
                || codeUnit === 45
                || codeUnit === 95
                || (codeUnit >= 48 && codeUnit <= 57)
                || (codeUnit >= 65 && codeUnit <= 90)
                || (codeUnit >= 97 && codeUnit <= 122)) {
                result += character;
                continue;
            }

            result += `\\${character}`;
        }

        return result;
    }

    function initAll() {
        document.querySelectorAll('[data-dashboard-root]').forEach(initDashboard);
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', initAll, { once: true });
    } else {
        initAll();
    }

    window.addEventListener(favoriteChangedEvent, handleExternalFavoriteChanged);
    window.addEventListener(notificationChangedEvent, handleExternalNotificationChanged);
    window.addEventListener(pushEventName, handleDashboardPushEvent);
    window.addEventListener('beforeunload', () => {
        musicObjectUrls.forEach((url) => URL.revokeObjectURL(url));
        musicObjectUrls.clear();
        blankImageObjectUrls.forEach((url) => URL.revokeObjectURL(url));
        blankImageObjectUrls.clear();
    });
})();
