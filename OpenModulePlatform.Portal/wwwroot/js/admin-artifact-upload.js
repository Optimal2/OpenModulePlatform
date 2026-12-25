// File: OpenModulePlatform.Portal/wwwroot/js/admin-artifact-upload.js
(() => {
    'use strict';

    const fileInput = document.getElementById('Input_ZipFile');
    const appSelect = document.getElementById('Input_AppId');
    const packageType = document.getElementById('Input_PackageType');
    const targetName = document.getElementById('Input_TargetName');
    const version = document.getElementById('Input_Version');
    const relativePath = document.getElementById('Input_RelativePath');
    const tokenPattern = /^[A-Za-z0-9][A-Za-z0-9._+-]*$/;

    const fieldStateKey = 'omp.portal.artifactUpload.fieldState';
    const fields = [appSelect, packageType, targetName, version, relativePath].filter(Boolean);
    const editedFields = new Set();
    const filledFields = new Set();

    // Values set by this script raise no events, so these listeners see only the user's edits.
    fields.forEach(element => {
        const markEdited = () => editedFields.add(element);
        element.addEventListener('input', markEdited);
        element.addEventListener('change', markEdited);
    });

    // A rejected upload shows the posted values again, but the file must be chosen again.
    // Remember who set each value, so that the second choice treats them as the first one did.
    const storedState = JSON.parse(window.sessionStorage.getItem(fieldStateKey) || 'null');
    window.sessionStorage.removeItem(fieldStateKey);
    if (storedState && [targetName, version, relativePath].some(element => element?.value)) {
        fields.filter(element => storedState.edited.includes(element.id))
            .forEach(element => editedFields.add(element));
        fields.filter(element => storedState.filled.includes(element.id))
            .forEach(element => filledFields.add(element));
    }

    fileInput?.form?.addEventListener('submit', () => {
        window.sessionStorage.setItem(fieldStateKey, JSON.stringify({
            edited: Array.from(editedFields, element => element.id),
            filled: Array.from(filledFields, element => element.id)
        }));
    });

    const fillUnlessEdited = (element, value) => {
        if (!element || (element.value && editedFields.has(element))) {
            return;
        }

        element.value = value;
        editedFields.delete(element);
        filledFields.add(element);
    };

    const clearFilledFields = () => {
        filledFields.forEach(element => {
            if (!editedFields.has(element)) {
                element.value = '';
            }
        });
        filledFields.clear();
    };

    const pathSegment = value =>
        value.trim().replace(/\s+/g, '-').replace(/[^A-Za-z0-9._+-]/g, '-');

    const packagePathSegment = value => {
        switch (value.trim().toLowerCase()) {
            case 'web-app':
                return 'web';
            case 'service-app':
                return 'service';
            case 'host-agent':
                return 'hostagent';
            case 'worker-host':
                return 'host';
            case 'worker':
            case 'worker-plugin':
                return 'worker';
            default:
                return pathSegment(value);
        }
    };

    const defaultRelativePath = metadata => {
        let targetSegment = pathSegment(metadata.targetName);
        let packageSegment = packagePathSegment(metadata.packageType);

        if ((packageSegment === 'web' || packageSegment === 'service')
            && targetSegment.toLowerCase().endsWith(`-${packageSegment}`)) {
            targetSegment = targetSegment.slice(0, -1 * (`-${packageSegment}`.length));
        } else if (packageSegment === 'service' && targetSegment.toLowerCase().endsWith('-backend')) {
            // Match existing installer artifact roots such as example-module/backend,
            // even when the upload target uses the friendlier example-module-backend.
            targetSegment = targetSegment.slice(0, -1 * '-backend'.length);
            packageSegment = 'backend';
        }

        return `${targetSegment}/${packageSegment}/${pathSegment(metadata.version)}`;
    };

    const parseMetadata = name => {
        if (!name || !name.toLowerCase().endsWith('.zip')) {
            return null;
        }

        const baseName = name.slice(0, -4);
        const parts = baseName.split('__');
        if (parts.length !== 5 || parts.some(part => !tokenPattern.test(part))) {
            return null;
        }

        return {
            moduleKey: parts[0],
            appKey: parts[1],
            packageType: parts[2],
            targetName: parts[3],
            version: parts[4]
        };
    };

    const findOptionValue = (select, matches) =>
        Array.from(select?.options || []).find(matches)?.value || '';

    fileInput?.addEventListener('change', () => {
        const metadata = parseMetadata(fileInput.files?.[0]?.name || '');
        if (!metadata) {
            // The previous file's identity must not be submitted with this file.
            clearFilledFields();
            return;
        }

        fillUnlessEdited(appSelect, findOptionValue(appSelect, option =>
            (option.dataset.moduleKey || '').toLowerCase() === metadata.moduleKey.toLowerCase()
            && (option.dataset.appKey || '').toLowerCase() === metadata.appKey.toLowerCase()));
        fillUnlessEdited(packageType, findOptionValue(packageType, option =>
            option.value.toLowerCase() === metadata.packageType.toLowerCase()));
        fillUnlessEdited(targetName, metadata.targetName);
        fillUnlessEdited(version, metadata.version);
        fillUnlessEdited(relativePath, defaultRelativePath(metadata));
    });
})();
