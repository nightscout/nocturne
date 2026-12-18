import { mount } from 'svelte';
import { getEngineHost } from '../src';
import { prewarmEngine } from '../src/prewarm';
import Scenario from './Scenario.svelte';
import { begin } from './hooks';

const query = new URLSearchParams(location.search);
const scenario = query.get('s') ?? 'hero';
const n = Number(query.get('n')) || undefined;

(window as unknown as { __benchEngineStats: () => unknown }).__benchEngineStats = () => getEngineHost().stats();

// `prewarm=1` starts the engine boot at module evaluation, as an SSR host's client entry would;
// `hydrate=<ms>` holds the mount back by that long, standing in for the app's own hydration.
if (query.get('prewarm') === '1') void prewarmEngine();

async function start() {
  if (query.get('warm') === '1') await getEngineHost().warm();
  const hydrate = Number(query.get('hydrate')) || 0;
  if (hydrate > 0) await new Promise((resolve) => setTimeout(resolve, hydrate));
  begin();
  mount(Scenario, { target: document.body, props: { scenario, n } });
}
void start();
