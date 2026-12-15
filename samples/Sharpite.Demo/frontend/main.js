import { greet, demoService, events, requests, isSmokeTest, completeSmokeTest } from "./sharpite/bindings.js";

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
if (await isSmokeTest()) {
  if (location.search === "?preview") {
    await completeSmokeTest("preview");
  } else {
    await demoService.sendPulse();
    const selected = await demoService.readSelection();
    await completeSmokeTest([element("greeting").textContent, lastSource, selected].join("|"));
  }
}
