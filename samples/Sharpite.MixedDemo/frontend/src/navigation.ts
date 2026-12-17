import { isSmokeTest } from '@sharpite/bindings';

interface ProbeStatus {
  redirects: number;
  arrivals: number;
  target: string;
}

async function status(): Promise<ProbeStatus> {
  const response = await fetch('/__probe/status');
  if (!response.ok) throw new Error('The navigation fixture is unavailable.');
  return response.json();
}

export async function checkNavigation() {
  const initial = await status();
  if (initial.arrivals || initial.redirects) throw new Error('Expected a fresh navigation test.');
  const child = document.createElement('iframe');
  document.body.append(child);
  try {
    const frame = child.contentWindow;
    if (!frame || '__sharpite' in frame || '__sharpitePost' in frame)
      throw new Error('Unexpected bridge in a child frame.');
  } finally { child.remove(); }

  const popup = window.open(initial.target);
  if (popup && !popup.closed) {
    popup.close();
    throw new Error('Popup should have been denied.');
  }
  location.assign('/__probe/redirect');
  for (let attempt = 0; attempt < 80; attempt++) {
    await new Promise(resolve => setTimeout(resolve, 25));
    if ((await status()).redirects === 1) break;
  }
  // Give the browser a turn to process the 302 even on a busy CI runner.
  await new Promise(resolve => setTimeout(resolve, 250));
  const result = await status();
  if (result.redirects !== 1 || result.arrivals !== 0 || !await isSmokeTest())
    throw new Error('The redirect escaped the trusted port or disconnected the bridge.');
}
