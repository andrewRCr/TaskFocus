const selector = "[data-save-editor]";
let entries = new WeakMap();
const dirty = new Set();
let pending = false;
let armed = false;
let receiver;
let version = 0;

function warn(event) {
    event.preventDefault();
    event.returnValue = true;
}

function refresh() {
    const needed = pending || dirty.size > 0;
    if (needed === armed) return;
    armed = needed;
    if (armed) window.addEventListener("beforeunload", warn);
    else window.removeEventListener("beforeunload", warn);
}

function setDirty(element, changed) {
    const wasDirty = dirty.size > 0;
    if (changed) dirty.add(element);
    else dirty.delete(element);
    refresh();
    if (wasDirty !== (dirty.size > 0)) receiver.invokeMethodAsync("EditorsChanged");
}

function differs(element, value, baseline) {
    const sameNumber = element.hasAttribute("data-save-number") && baseline !== "" &&
        /^\s*\+?\d+\s*$/.test(value) && Number(value) === Number(baseline);
    return value !== baseline && !sameNumber;
}

function change(element, value) {
    const baseline = element.dataset.saveBaseline ?? "";
    const previous = entries.get(element);
    const accepted = previous?.baseline === baseline ? previous.accepted : undefined;
    entries.set(element, { version: ++version, baseline, accepted, value, key: element.dataset.saveEditor });
    setDirty(element, value !== accepted && differs(element, value, baseline));
}

export function initialize(dotnet) {
    receiver = dotnet;
    document.addEventListener("input", event => {
        if (!event.target.matches("input,textarea") || event.target.readOnly) return;
        const editor = event.target.closest(selector);
        if (editor) change(editor, event.target.value);
    }, true);
    new MutationObserver(() => {
        for (const element of dirty) {
            const entry = entries.get(element);
            if (!element.isConnected || element.dataset.saveEditor !== entry.key) {
                entries.delete(element);
                setDirty(element, false);
            }
        }
    }).observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ["data-save-editor"] });
}

export function update(queued, reset) {
    pending = queued;
    if (reset) {
        entries = new WeakMap();
        dirty.clear();
    }
    refresh();
}

function find(key) {
    return document.querySelector(`[data-save-editor="${CSS.escape(key)}"]`);
}

export function capture(key) {
    const element = find(key);
    return element ? entries.get(element)?.version ?? 0 : 0;
}

export function mark(key, value) {
    const element = find(key);
    const previous = element && entries.get(element);
    if (element && (previous?.value !== value || previous.baseline !== (element.dataset.saveBaseline ?? "")))
        change(element, value);
}

export function reconcileBaselineText(key, text) {
    const element = find(key);
    const entry = element && entries.get(element);
    if (!entry || text !== entry.baseline || !dirty.has(element)) return;
    // control callbacks can precede the render that replaces the raw input
    requestAnimationFrame(() => {
        if (!element.isConnected || entries.get(element) !== entry || element.dataset.saveEditor !== key) return;
        const input = element.matches("input") ? element : element.querySelector("input");
        if (input?.value === text) change(element, text);
    });
}

export function rebase(key, baseline) {
    const element = find(key);
    const entry = element && entries.get(element);
    if (!entry || entry.baseline === baseline) return;
    entry.baseline = baseline;
    entry.accepted = undefined;
    setDirty(element, differs(element, entry.value, baseline));
}

export function keepTyped(key, baseline) {
    const element = find(key);
    if (!dirty.has(element)) return false;
    rebase(key, baseline);
    return dirty.has(element);
}

export function finish(key, expected, resetValue) {
    const element = find(key);
    const entry = element && entries.get(element);
    if ((entry?.version ?? 0) !== expected) return false;
    if (entry && resetValue === null) {
        // a valid no-op can leave its original spelling visible
        entry.accepted = entry.value;
        entry.baseline = element.dataset.saveBaseline ?? "";
        setDirty(element, false);
    } else if (element && resetValue !== null) {
        change(element, resetValue);
    }
    return true;
}

export function hasEditorChanges() {
    return dirty.size > 0;
}
