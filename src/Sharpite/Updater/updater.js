'use strict';

const bridge = globalThis.__sharpite;
const heading = document.getElementById('heading');
const status = document.getElementById('status');
const notes = document.getElementById('notes');
const changes = document.getElementById('changes');
const transfer = document.getElementById('transfer');
const transferLabel = document.getElementById('transfer-label');
const progress = document.getElementById('progress');
const bytes = document.getElementById('bytes');
const primary = document.getElementById('primary');
const secondary = document.getElementById('secondary');
const number = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });
let release;
let downloadController;
let action;

const updater = (method, args = [], signal) => bridge.invoke(`desktop:updater.${method}`, args, undefined, signal);

function show(title, detail, primaryLabel, run, secondaryLabel = 'Close', error = false) {
  heading.textContent = title;
  status.textContent = detail;
  status.classList.toggle('error', error);
  primary.hidden = !primaryLabel;
  primary.textContent = primaryLabel ?? '';
  action = run;
  secondary.textContent = secondaryLabel;
  secondary.disabled = false;
}

function fileSize(value) {
  if (value >= 1024 * 1024 * 1024) return `${number.format(value / (1024 * 1024 * 1024))} GiB`;
  if (value >= 1024 * 1024) return `${number.format(value / (1024 * 1024))} MiB`;
  if (value >= 1024) return `${number.format(value / 1024)} KiB`;
  return `${number.format(value)} B`;
}

async function check() {
  notes.hidden = true;
  show('Checking for updates', 'Looking for a newer release.');
  try {
    if (!await updater('isAvailable')) {
      show('Updates unavailable', 'This installation does not support in-app updates.');
      return;
    }
    release = await updater('check');
    if (!release) {
      show('You’re up to date', 'You have the latest version for this installation.', 'Check again', check);
      return;
    }
    changes.textContent = release.notes ?? '';
    notes.hidden = !changes.textContent.trim();
    show(`Version ${release.version} is available`, `Download size ${fileSize(release.size)}.`, 'Download', download, 'Later');
  } catch {
    show('Couldn’t check for updates', 'Check your connection and try again.', 'Try again', check, 'Close', true);
  }
}

async function download() {
  const controller = new AbortController();
  downloadController = controller;
  transfer.hidden = false;
  transferLabel.textContent = 'Download progress';
  progress.max = release.size;
  progress.value = 0;
  bytes.textContent = `${fileSize(0)} / ${fileSize(release.size)}`;
  show(`Downloading version ${release.version}`, 'You can keep working while it downloads.', null, null, 'Cancel download');
  const stop = bridge.on('desktop:updater.progress', event => {
    if (event.id !== release.id || controller.signal.aborted) return;
    progress.value = event.received;
    bytes.textContent = `${fileSize(event.received)} / ${fileSize(event.total)}`;
    if (event.received === event.total) {
      transferLabel.textContent = 'Verifying download';
      progress.removeAttribute('value');
    }
  });
  try {
    await updater('download', [release.id], controller.signal);
    show('Ready to install', 'The app will close and restart to apply the update.', 'Install and restart', install, 'Later');
  } catch {
    if (controller.signal.aborted) {
      // Discard also covers an abort that arrived immediately after staging completed.
      try { await updater('discard', [release.id]); } catch { /* The document will clean up on close. */ }
      show('Download cancelled', 'Check again when you’re ready to update.', 'Check again', check);
    } else {
      show('Couldn’t download the update', 'Check your connection and available disk space, then try again.',
        'Try again', download, 'Later', true);
    }
  } finally {
    stop();
    downloadController = null;
    transfer.hidden = true;
  }
}

async function install() {
  show('Installing update', 'The app is closing to apply the verified release.');
  secondary.disabled = true;
  try {
    await updater('install', [release.id]);
  } catch {
    show('Couldn’t start installation', 'Try again, or close this window to install later.', 'Try again', install, 'Later', true);
  }
}

primary.addEventListener('click', () => action?.());
secondary.addEventListener('click', () => {
  if (downloadController) {
    secondary.disabled = true;
    secondary.textContent = 'Cancelling download';
    downloadController.abort();
  } else {
    void bridge?.invoke('desktop:window.close', []).catch(() => {});
  }
});

if (bridge) {
  void bridge.invoke('desktop:app.getInfo', []).then(info => {
    document.getElementById('app').textContent = info.name;
  }).catch(() => {});
  void check();
} else {
  show('Updates unavailable', 'Close this window and open Software Update again.', null, null, 'Close', true);
  secondary.hidden = true;
}
