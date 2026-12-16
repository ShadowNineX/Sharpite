import { greet, demoService, events, requests, isSmokeTest, completeSmokeTest } from "./sharpite/bindings.js";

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
  show("greeting", await greet(name()));
};
element("read").onclick = async () => show("selection", "C# received “" + await demoService.readSelection() + "”");
element("pulse").onclick = () => demoService.sendPulse();
element("pick").onclick = async () => show("response", await demoService.pickFile() || "No file selected");
element("notify").onclick = () => demoService.notify();
element("exit").onclick = () => demoService.exit();

show("greeting", await greet(name()));
show("status", "●  Connected");
async function checkRoundTrip() {
  await demoService.sendPulse();
  const selected = await demoService.readSelection();
  await completeSmokeTest([element("greeting").textContent, lastSource, selected].join("|"));
}
if (location.search !== "?transient" && await isSmokeTest()) {
  if (location.search === "?preview") {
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
    if (await greet(name()) !== element("greeting").textContent) throw new Error("Bridge disconnected");
    history.replaceState({ returning: true }, "");
    addEventListener("pageshow", event => { if (event.persisted) void checkRoundTrip(); });
    location.assign("/?second");
  }
}
