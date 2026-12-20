import { events, nativePlugin } from '/sharpite/bindings.js';

const result = document.querySelector('#result');

async function check() {
  let unsubscribe;
  const notice = new Promise(resolve => {
    unsubscribe = events.nativePluginNotice.on(resolve);
  });
  try {
    const calculation = await nativePlugin.calculate(21);
    const language = calculation === 'java:42' ? 'java' : calculation === 'kotlin:42' ? 'kotlin' : null;
    if (!language) throw new Error(`Unexpected native calculation: ${calculation}`);

    await nativePlugin.scheduleNotice();
    const event = await notice;
    if (event.message !== `${language}:plugin-signal`) throw new Error(`Unexpected native notice: ${event.message}`);
    result.textContent = `PASS: ${language} callback and native event`;
  } catch (error) {
    result.textContent = `FAIL: ${error.message}`;
  } finally {
    unsubscribe();
  }
}

void check();
