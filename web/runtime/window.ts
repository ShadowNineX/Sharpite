type Post = (kind: string, name: string, data?: unknown) => void;

const property = "--sharpite-region";
const interactive = "button,a,input,select,textarea,[contenteditable],[role=button]";
const controls = new Set(["minimize", "maximize", "restore", "toggle-maximize", "close"]);

function region(element: Element): string {
  return element.getAttribute("data-sharpite-window") ||
    (element.hasAttribute("data-sharpite-no-drag") ? "no-drag" : "") ||
    (element.hasAttribute("data-sharpite-drag") ? "drag" : "") ||
    getComputedStyle(element).getPropertyValue(property).trim();
}

function hit(target: Element) {
  for (let node: Element | null = target; node; node = node.parentElement) {
    const value = region(node);
    if (node.matches(":disabled,[aria-disabled=true]") || value === "no-drag") break;
    if (controls.has(value)) return value;
    if (node.matches(interactive)) break;
    if (value === "drag") return value;
  }
  return "";
}

function visibleButton(element: Element) {
  if (!element.isConnected || element.closest("[inert], [aria-hidden=true]") ||
      element.matches(":disabled,[aria-disabled=true]")) return false;
  const rect = element.getBoundingClientRect();
  if (!rect.width || !rect.height) return false;
  const atCenter = document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2);
  return atCenter !== null && element.contains(atCenter);
}

function nativeRegions(post: Post, enabled: () => boolean) {
  let maximize: Element | undefined;
  let previous = "";
  let scheduled = false;
  const dirty = new Set<Element>();
  const buttons = new Set<Element>();
  const size = new ResizeObserver(schedule);

  function update(element: Element) {
    const value = region(element);
    const native = value === "drag" && !element.matches(interactive) ? "drag" :
      value === "no-drag" || controls.has(value) ? "no-drag" : "";
    if (native && element.getAttribute("data-sharpite-native") !== native) element.setAttribute("data-sharpite-native", native);
    if (!native) element.removeAttribute("data-sharpite-native");
    if (value === "maximize" || value === "toggle-maximize") {
      buttons.add(element);
      size.observe(element);
    } else if (buttons.delete(element)) size.unobserve(element);
  }

  function refresh() {
    scheduled = false;
    if (!enabled()) return;
    for (const root of dirty) {
      if (!root.isConnected) continue;
      update(root);
      root.querySelectorAll("*").forEach(update);
    }
    dirty.clear();
    for (const button of buttons) {
      if (!button.isConnected) {
        size.unobserve(button);
        buttons.delete(button);
      }
    }
    const next = Array.from(buttons).find(visibleButton);
    if (maximize !== next) {
      maximize?.removeAttribute("data-sharpite-hover");
      maximize = next;
    }
    const scale = window.devicePixelRatio;
    const rect = next?.getBoundingClientRect();
    const bounds = next && rect && {
      left: Math.round(rect.left * scale), top: Math.round(rect.top * scale),
      right: Math.round(rect.right * scale), bottom: Math.round(rect.bottom * scale),
      toggle: region(next) === "toggle-maximize",
    };
    const key = JSON.stringify(bounds) ?? "";
    if (key !== previous) {
      previous = key;
      post("window", "maximize-region", bounds);
    }
  }

  function schedule() {
    if (scheduled || !enabled()) return;
    scheduled = true;
    requestAnimationFrame(refresh);
  }

  function rescan() {
    dirty.clear();
    dirty.add(document.documentElement);
    schedule();
  }

  // Check only changed subtrees on edits. Scrolling needs a new rectangle,
  // not a computed-style walk of the entire application.
  new MutationObserver(records => {
    if (!enabled()) return;
    for (const record of records) {
      if (record.type === "attributes" && record.target instanceof Element) dirty.add(record.target);
      record.addedNodes.forEach(node => { if (node instanceof Element) dirty.add(node); });
    }
    schedule();
  }).observe(document.documentElement, {
    subtree: true, childList: true, attributes: true,
    attributeFilter: ["class", "style", "hidden", "disabled", "inert", "open", "popover", "aria-disabled", "aria-hidden",
      "data-sharpite-drag", "data-sharpite-no-drag", "data-sharpite-window"],
  });
  size.observe(document.documentElement);
  addEventListener("resize", rescan);
  addEventListener("scroll", schedule, true);
  addEventListener("load", event => { if (event.target instanceof HTMLLinkElement) rescan(); else schedule(); }, true);
  addEventListener("toggle", schedule, true);
  addEventListener("transitionend", schedule);
  addEventListener("animationend", schedule);
  addEventListener("pageshow", () => { previous = ""; rescan(); });
  rescan();
  return {
    rescan() { previous = ""; rescan(); },
    hover(hovered: boolean) { maximize?.toggleAttribute("data-sharpite-hover", hovered); },
  };
}

export function installWindowControls(post: Post, windows: boolean, enabled: boolean) {
  let ready = false;
  let installed = false;
  let regions: ReturnType<typeof nativeRegions> | undefined;
  function apply() {
    document.documentElement.toggleAttribute("data-sharpite-borderless", enabled);
    if (!enabled) {
      regions?.hover(false);
      document.querySelectorAll('[data-sharpite-native]').forEach(node => node.removeAttribute('data-sharpite-native'));
      return;
    }
    if (installed) {
      regions?.rescan();
      return;
    }
    installed = true;
    const style = document.createElement("style");
    style.textContent = `
      @property --sharpite-region { syntax: "*"; inherits: false; initial-value: none }
      [data-sharpite-borderless] [data-sharpite-native="drag"] { -webkit-app-region: drag }
      [data-sharpite-borderless] :is([data-sharpite-native="no-drag"], [data-sharpite-native="drag"] :is(${interactive})) { -webkit-app-region: no-drag }
    `;
    document.head?.append(style);
    if (windows) regions = nativeRegions(post, () => enabled);
  }
  addEventListener("DOMContentLoaded", () => {
    ready = true;
    apply();
  }, { once: true });
  addEventListener("mousedown", event => {
    if (!enabled || !event.isTrusted || event.defaultPrevented || event.button !== 0 || !(event.target instanceof Element)) return;
    if (hit(event.target) !== "drag") return;
    event.preventDefault();
    post("window", event.detail === 2 ? "toggle-maximize" : "drag");
  });
  addEventListener("click", event => {
    if (!enabled || !event.isTrusted || event.defaultPrevented || event.button !== 0 || !(event.target instanceof Element)) return;
    const action = hit(event.target);
    if (!controls.has(action)) return;
    event.preventDefault();
    post("window", action);
  });
  return {
    setEnabled(value: boolean) {
      if (enabled === value) return;
      enabled = value;
      if (ready) apply();
    },
    hover(hovered: boolean) { if (enabled) regions?.hover(hovered); },
  };
}
