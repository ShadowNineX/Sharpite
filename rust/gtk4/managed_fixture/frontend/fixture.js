import { respond, acknowledge } from '/sharpite/bindings.js';

await acknowledge(await respond('fixture'));
