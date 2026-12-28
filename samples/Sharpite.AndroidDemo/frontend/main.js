import * as bindings from '/sharpite/bindings.js';

const { greeter, haptics, deepLinks, events, mobileClipboard, mobileGeolocation, biometrics, mobileOsInfo, mobileOpener } = bindings;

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

if (mobileClipboard) {
  const section = document.querySelector('#clipboard');
  const text = section.querySelector('#clipboard-text');
  const result = section.querySelector('#clipboard-result');
  const actions = {
    copy: async () => {
      await mobileClipboard.writeText(text.value);
      return 'Text copied.';
    },
    sensitive: async () => {
      await mobileClipboard.writeSensitiveText(text.value);
      return 'Sensitive text copied.';
    },
    read: async () => {
      const value = await mobileClipboard.readText();
      return value ? `Clipboard: ${value}` : 'Clipboard is empty.';
    },
    clear: async () => {
      await mobileClipboard.clear();
      return 'Clipboard cleared.';
    },
  };
  for (const button of section.querySelectorAll('[data-clipboard]')) {
    button.addEventListener('click', async () => {
      try { result.textContent = await actions[button.dataset.clipboard](); }
      catch (error) {
        if (error.code === 'clipboard_denied') result.textContent = 'Clipboard operation disabled.';
        else if (error.code === 'clipboard_unavailable') result.textContent = 'Clipboard is unavailable.';
        else result.textContent = 'Clipboard operation failed.';
      }
    });
  }
  section.hidden = false;
}

if (mobileGeolocation) {
  const section = document.querySelector('#location');
  const precise = section.querySelector('#location-precise');
  const result = section.querySelector('#location-result');
  const watchButton = section.querySelector('[data-location="watch"]');
  const stopButton = section.querySelector('[data-location="stop"]');
  const options = () => ({ enableHighAccuracy: precise.checked });
  let iterator;

  function showPosition(prefix, position) {
    result.textContent = `${prefix} ${position.latitude.toFixed(5)}, ${position.longitude.toFixed(5)}`;
  }

  function showError(error) {
    result.textContent = {
      geolocation_denied: 'Location access is denied.',
      geolocation_unavailable: 'Location is unavailable.',
      geolocation_timeout: 'No location arrived before the deadline.',
    }[error.code] ?? 'Location request failed.';
  }

  const actions = {
    permission: async () => {
      result.textContent = `Location permission: ${await mobileGeolocation.checkPermissions()}`;
    },
    allow: async () => {
      result.textContent = `Location permission: ${await mobileGeolocation.requestPermissions(precise.checked)}`;
    },
    read: async () => {
      result.textContent = 'Waiting for location…';
      showPosition('Location:', await mobileGeolocation.getCurrentPosition(options()));
    },
    watch: async () => {
      const current = mobileGeolocation.watchPosition(options());
      iterator = current;
      watchButton.disabled = true;
      stopButton.disabled = false;
      result.textContent = 'Waiting for location updates…';
      try {
        for await (const position of current) {
          if (iterator === current) showPosition('Watched location:', position);
        }
      } catch (error) {
        if (iterator === current) showError(error);
      } finally {
        if (iterator === current) {
          iterator = undefined;
          watchButton.disabled = false;
          stopButton.disabled = true;
        }
      }
    },
    stop: async () => {
      const current = iterator;
      iterator = undefined;
      await current?.return?.();
      watchButton.disabled = false;
      stopButton.disabled = true;
      result.textContent = 'Location watch stopped.';
    },
  };
  for (const button of section.querySelectorAll('[data-location]')) {
    button.addEventListener('click', () => void actions[button.dataset.location]().catch(showError));
  }
  section.hidden = false;
}

if (biometrics) {
  const section = document.querySelector('#biometrics');
  const credential = section.querySelector('#device-credential');
  const result = section.querySelector('#biometric-result');
  const actions = {
    check: async () => {
      const { kind, code } = await biometrics.checkStatus(credential.checked);
      return `Authentication status: ${code} (${kind})`;
    },
    authenticate: async () => {
      await biometrics.authenticate('Confirm your identity in the Sharpite demo.', {
        title: 'Sharpite demo',
        cancelTitle: 'Cancel demo authentication',
        allowDeviceCredential: credential.checked,
      });
      return 'Authentication confirmed.';
    },
  };
  for (const button of section.querySelectorAll('[data-biometric]')) {
    button.addEventListener('click', async () => {
      try { result.textContent = await actions[button.dataset.biometric](); }
      catch (error) {
        result.textContent = {
          biometrics_denied: 'Authentication access is denied.',
          biometrics_unavailable: 'Authentication is unavailable.',
          biometrics_canceled: 'Authentication canceled.',
          biometrics_failed: 'Authentication failed.',
          biometrics_busy: 'Authentication is already in progress.',
        }[error.code] ?? 'Authentication request failed.';
      }
    });
  }
  section.hidden = false;
}

if (mobileOsInfo) {
  const section = document.querySelector('#system-info');
  const result = section.querySelector('output');
  section.querySelector('button').addEventListener('click', async () => {
    try {
      const { platform, version, architecture, locale } = await mobileOsInfo.getInfo();
      result.textContent = `${platform} ${version} (${architecture})${locale ? `, ${locale}` : ''}`;
    } catch { result.textContent = 'System details are unavailable.'; }
  });
  section.hidden = false;
}

if (mobileOpener) {
  const section = document.querySelector('#opener');
  const address = section.querySelector('#open-address');
  const result = section.querySelector('output');
  for (const button of section.querySelectorAll('[data-presentation]')) {
    button.addEventListener('click', async () => {
      try {
        await mobileOpener.openUrl(address.value, button.dataset.presentation);
        result.textContent = 'The system accepted the link.';
      } catch (error) {
        result.textContent = {
          mobile_opener_denied: 'This link is outside the opener scope.',
          mobile_opener_unavailable: 'The link handler is unavailable.',
        }[error.code] ?? 'Opening the link failed.';
      }
    });
  }
  section.hidden = false;
}
