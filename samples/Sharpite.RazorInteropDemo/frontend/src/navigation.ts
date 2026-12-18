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

export async function checkNavigation(interact: () => Promise<void>) {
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
  const deadline = performance.now() + 10_000;
  while ((await status()).redirects === 0) {
    if (performance.now() >= deadline) throw new Error('The redirect probe did not receive a request.');
    await new Promise(resolve => setTimeout(resolve, 25));
  }
  // The document must survive the 302 and remain interactive through all six checks.
  await interact();
  const result = await status();
  if (result.redirects !== 1 || result.arrivals !== 0 || !await isSmokeTest())
    throw new Error('The redirect escaped the trusted port or disconnected the bridge.');
}
