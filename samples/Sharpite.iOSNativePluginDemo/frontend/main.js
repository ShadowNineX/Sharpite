import { events, isPluginSmokeEnabled, nativeGreeting, reportPluginSmoke } from '/sharpite/bindings.js';

const form = document.querySelector('form');
const name = document.querySelector('#name');
const button = form.querySelector('button');
const greeting = document.querySelector('#greeting');
const callback = document.querySelector('#callback');

async function greet(value) {
  let stop;
  let deadline;
  const nativeEvent = new Promise((resolve, reject) => {
    stop = events.nativeGreetingReceived.on(event => resolve(event.message));
    deadline = setTimeout(() => reject(new Error('The Swift delegate did not respond.')), 5000);
  });
  try {
    const [reply, message] = await Promise.all([nativeGreeting.greet(value), nativeEvent]);
    greeting.textContent = reply;
    callback.textContent = message;
    return [reply, message];
  } finally {
    stop();
    clearTimeout(deadline);
  }
}

form.addEventListener('submit', async event => {
  event.preventDefault();
  button.disabled = true;
  greeting.textContent = '';
  callback.textContent = '';
  try { await greet(name.value); }
  catch (error) { callback.textContent = error.message; }
  finally { button.disabled = false; }
});

if (await isPluginSmokeEnabled()) {
  button.disabled = true;
  try { await reportPluginSmoke(...await greet('Simulator')); }
  catch { await reportPluginSmoke(null, null); }
  finally { button.disabled = false; }
}
