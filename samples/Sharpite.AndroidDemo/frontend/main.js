import * as bindings from '/sharpite/bindings.js';

const { greeter, haptics, deepLinks, events } = bindings;

const form = document.querySelector('form');
const name = document.querySelector('#name');
const result = document.querySelector('output');

async function greet() {
  try { result.textContent = await greeter.greet(name.value); }
  catch { result.textContent = 'Could not reach the greeting service.'; }
}

form.addEventListener('submit', event => {
  event.preventDefault();
  void greet();
});
void greet();

if (bindings.isSimulatorSmokeEnabled) {
  void (async () => {
    if (await bindings.isSimulatorSmokeEnabled()) {
      await bindings.reportSimulatorGreeting(await greeter.greet('Simulator'));
    }
  })();
}

if (haptics) {
  const section = document.querySelector('#haptics');
  const feedbackResult = section.querySelector('#feedback-result');
  const feedback = {
    impact: () => haptics.impactFeedback('medium'),
    notification: () => haptics.notificationFeedback('success'),
    selection: () => haptics.selectionFeedback(),
    vibration: () => haptics.vibrate(150),
  };
  for (const button of section.querySelectorAll('[data-feedback]')) {
    button.addEventListener('click', async () => {
      try {
        const submitted = await feedback[button.dataset.feedback]();
        feedbackResult.textContent = `${button.textContent} ${submitted ? 'submitted' : 'unavailable'}`;
      } catch (error) {
        feedbackResult.textContent = error.code === 'haptics_denied' ? 'Feedback disabled for this activity.' : 'Feedback failed.';
      }
    });
  }
  section.hidden = false;
}

if (deepLinks) {
  const section = document.querySelector('#links');
  const currentLink = section.querySelector('#current-link');
  let sequence = 0;
  const showLink = link => {
    if (link && link.sequence > sequence) {
      sequence = link.sequence;
      currentLink.textContent = link.url;
    }
  };
  events.mobileDeepLinkOpened.on(showLink);
  void deepLinks.getCurrent().then(showLink);
  section.hidden = false;
}
