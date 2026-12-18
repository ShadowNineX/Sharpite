import { desktop, greet, GreetingError, demoService, events, requests, isSmokeTest, completeSmokeTest } from "./sharpite/bindings.js";

document.body.classList.toggle("transparent", location.search === "?transparent");

const element = id => document.getElementById(id);
const show = (id, value) => { element(id).textContent = value; };
const name = () => element("name").value;
let count = 0;

window.addEventListener("unhandledrejection", ({ reason }) => show("status", reason.message));
requests.getSelection.handle(() => window.getSelection()?.toString() || name());
let lastSource;
requests.getPulseState.handle(() => count + ":" + lastSource);
events.pulse.on(({ source }) => {
  lastSource = source;
  show("response", "Received an event from " + source);
  show("count", ++count);
});
document.querySelector("form").onsubmit = async event => {
  event.preventDefault();
  try { show("greeting", await greet(name())); }
  catch (error) {
    if (!(error instanceof GreetingError)) throw error;
    show("greeting", error.message);
    element(error.details).focus();
  }
};
element("read").onclick = async () => show("selection", "C# received “" + await demoService.readSelection() + "”");
element("pulse").onclick = () => demoService.sendPulse();
element("pick").onclick = async () => show("response", await demoService.pickFile() || "No file selected");
element("notify").onclick = async () => {
  show("response", "Sending…");
  try { show("response", await demoService.notify()); }
  catch { show("response", "Couldn’t send the notification."); }
};
element("exit").onclick = () => demoService.exit();
element("folder").onclick = async () => show("response", await desktop.dialogs.pickFolder() ?? "No folder selected");
element("fullscreen").onclick = () => desktop.window.toggleFullscreen();
element("zoom-in").onclick = () => desktop.webView.zoomIn();
element("zoom-out").onclick = () => desktop.webView.zoomOut();
element("zoom-reset").onclick = () => desktop.webView.resetZoom();
if (location.search !== "?preview" && location.search !== "?transient") {
  const update = state => {
    show("zoom-reset", state.zoom + "%");
    show("fullscreen", state.isFullscreen ? "Exit fullscreen" : "Fullscreen");
  };
  desktop.window.onChanged(update);
  desktop.files.onDropped(path => show("response", "Dropped " + path));
  update(await desktop.window.getState());
}

show("status", "●  Connected");
async function checkRoundTrip() {
  const greeting = element("greeting");
  if (greeting.textContent !== "Waiting for a call") throw new Error("Greeting appeared before submit");
  await new Promise(resolve => {
    const observer = new MutationObserver(() => {
      observer.disconnect();
      resolve();
    });
    observer.observe(greeting, { childList: true });
    document.querySelector("form").requestSubmit();
  });
  const current = await desktop.window.getState();
  if (await greet("Demo") !== "Hello, Demo!" || await greet("Demo", undefined) !== "Hello, Demo!" ||
      await greet("Demo", null) !== "Hello, Demo" || await greet("Demo", ".") !== "Hello, Demo.")
    throw new Error("Optional binding arguments did not round trip");
  if (current.name !== "main" || current.width <= 0 || current.height <= 0) throw new Error("Missing window state");
  const displays = await desktop.screen.getDisplays();
  if (!displays.some(d => d.bounds.width > 0 && d.scalePercent > 0)) throw new Error("Missing display");
  const info = await desktop.app.getInfo();
  if (!info.platform || info.id !== "org.sharpite.demo") throw new Error("Missing application identity");
  if (!(await desktop.files.acceptsDrops())) throw new Error("File drops were not enabled");
  if (!["light", "dark", "unknown"].includes(await desktop.theme.get())) throw new Error("Invalid theme");
  if (await desktop.storage.getProfile() !== "smoke") throw new Error("Incorrect profile");
  const paths = await desktop.paths.get();
  for (const key of ["downloads", "music", "videos"]) {
    if (paths[key] !== null && typeof paths[key] !== "string") throw new Error("Invalid path response");
  }
  try {
    await greet(" ");
    throw new Error("Expected a declared error");
  } catch (error) {
    if (!(error instanceof GreetingError) || error.code !== "name_required" || error.details !== "name") throw error;
  }
  const args = await desktop.activation.getInitialArguments();
  if (!args.includes("--smoke")) throw new Error("Missing arguments");
  if (args.includes("--test-shell")) {
    await desktop.taskbar.setIndeterminateProgress();
    await desktop.taskbar.setProgress(-1);
    await desktop.taskbar.setProgress(-2, undefined);
    await desktop.taskbar.setProgress(20);
    await desktop.taskbar.setProgress(30, undefined);
    await desktop.taskbar.setProgress(40, "paused");
    await desktop.taskbar.setProgress(80, "error");
    await desktop.taskbar.setBadge("2");
    await desktop.taskbar.clearProgress();
    await desktop.taskbar.setBadge("");
    const tasks = await desktop.appActions.list();
    if (tasks.length) {
      if (tasks.join(",") !== "new,open") throw new Error("Jump List actions missing");
      await desktop.appActions.setVisible(["open"]);
      await desktop.appActions.setVisible([]);
    }
  }
  if (!args.includes("--borderless")) {
    if (info.platform === "windows" || args.includes("--test-x11")) {
      for (const theme of ["light", "dark"]) await desktop.window.setTitleBarTheme(theme);
    }
    await desktop.window.setTitleBarTheme("system");
  }
  if (info.backend !== (args.includes("--chromium") ? "Chromium" : "System"))
    throw new Error("Incorrect webview backend");
  if (info.platform === "windows" && args.includes("--two-windows")) {
    await desktop.window.maximize();
    await desktop.windows.focus("main");
    await desktop.app.hide();
    await desktop.app.show();
    if (!(await desktop.window.getState()).isMaximized) throw new Error("Show lost the maximized state");
    await desktop.window.restore();
  }
  await expectDenied(desktop.startup.isEnabled());
  await expectDenied(desktop.devTools.open());
  await expectDenied(desktop.menus.popup([{ label: "Close", id: "close" }]));
  console.log("Sharpite desktop bindings passed");
  const titleChanged = new Promise(resolve => {
    const unsubscribe = desktop.window.onChanged(state => {
      if (state.title === "Desktop API check") { unsubscribe(); resolve(); }
    });
  });
  await desktop.window.setTitle("Desktop API check");
  await titleChanged;
  await desktop.window.setTitle(current.title);
  const beforeZoom = devicePixelRatio;
  const resolution = matchMedia(`(resolution: ${beforeZoom}dppx)`);
  const zoomChanged = new Promise(resolve => resolution.addEventListener("change", resolve, { once: true }));
  await desktop.webView.setZoom(120);
  if (info.backend === "Chromium") {
    if (devicePixelRatio === beforeZoom) await zoomChanged;
    if (devicePixelRatio === beforeZoom) throw new Error("Chromium did not apply the requested zoom");
  }
  if ((await desktop.window.getState()).zoom !== 120) throw new Error("Incorrect webview zoom");
  await desktop.webView.setZoom(current.zoom);
  await expectDenied(desktop.browser.openUrl("invalid"));
  await demoService.sendPulse();
  const selected = await demoService.readSelection();
  await completeSmokeTest([greeting.textContent, lastSource, selected].join("|"));
}
async function checkViewer() {
  const { windows } = desktop;
  const channel = new BroadcastChannel("sharpite-viewer-check");
  const checked = new Promise(resolve => {
    const messages = [];
    channel.onmessage = event => {
      messages.push(event.data);
      if (messages.length === 2 || event.data === "leaked") resolve(messages.join());
    };
  });
  try {
    await windows.open("viewer", "/viewer.html#check", "Viewer", 380, 200);
    if (!(await windows.list()).includes("viewer")) throw new Error("Missing viewer");
    const messages = await checked;
    if (messages !== "no-bridge,stayed") throw new Error("Viewer bridge or navigation check failed: " + messages);
    if (!await windows.focus("viewer")) throw new Error("Cannot focus viewer");
    if (!await windows.close("viewer")) throw new Error("Cannot close viewer");
    while ((await windows.list()).includes("viewer")) await new Promise(resolve => setTimeout(resolve, 50));
    if (await windows.focus("viewer")) throw new Error("Viewer still open");
    console.log("Sharpite viewer checks passed");
  } finally {
    channel.close();
  }
}
async function expectDenied(promise) {
  try { await promise; }
  catch (error) { if (error.message === "forbidden") return; throw error; }
  throw new Error("Unexpected desktop permission");
}
if (location.search !== "?transient" && await isSmokeTest()) {
  if (location.search === "?preview") {
    await expectDenied(desktop.window.getState());
    await expectDenied(desktop.app.hide());
    await checkViewer();
    await completeSmokeTest("preview");
  } else if (location.search === "?second") {
    history.back();
  } else if (history.state?.returning) {
    await checkRoundTrip();
  } else {
    // A fragment change and a denied navigation must preserve the live bridge.
    const changed = new Promise(resolve => addEventListener("hashchange", resolve, { once: true }));
    location.hash = "check";
    await changed;
    location.assign("about:blank");
    await new Promise(resolve => setTimeout(resolve, 100));
    if ((await desktop.window.getState()).name !== "main") throw new Error("Bridge disconnected");
    history.replaceState({ returning: true }, "");
    addEventListener("pageshow", event => { if (event.persisted) void checkRoundTrip(); });
    location.assign("/?second");
  }
}
