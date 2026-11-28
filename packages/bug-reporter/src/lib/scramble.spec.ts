import { markForCapture, processClone, scrambleText, seeded } from './scramble';
import { Shape, renderAll } from './annotate/shapes';

describe('scrambleText', () => {
  it('keeps length, case, spaces and punctuation but changes letters and digits', () => {
    const input = 'Hello World, £1,200.50!';
    const out = scrambleText(input, seeded(42));
    expect(out.length).toBe(input.length);
    expect(out).not.toBe(input);
    for (let i = 0; i < input.length; i++) {
      const a = input[i], b = out[i];
      if (/[a-z]/.test(a)) expect(b).toMatch(/[a-z]/);
      else if (/[A-Z]/.test(a)) expect(b).toMatch(/[A-Z]/);
      else if (/\d/.test(a)) expect(b).toMatch(/\d/);
      else expect(b).toBe(a);
    }
  });

  it('is stable for the same seed', () => {
    expect(scrambleText('Marlow Foods', seeded(7))).toBe(scrambleText('Marlow Foods', seeded(7)));
  });
});

describe('processClone', () => {
  function build(html: string) {
    const live = document.createElement('div');
    live.innerHTML = html;
    document.body.appendChild(live);
    return live;
  }

  it('scrambles text, masks inputs, redacts marked areas and keeps kept areas', () => {
    const live = build(`
      <p id="t">Jane Cooper</p>
      <nav class="keep"><a>Overview</a></nav>
      <span class="acct">GB29 NWBK 6016</span>
      <input id="email" value="jane@acme.example">
      <input id="pw" type="password" value="hunter2">`);
    const cleanup = markForCapture(live, { redact: ['.acct'], scramble: [], keep: ['.keep'] });
    const clone = live.cloneNode(true) as HTMLElement;
    cleanup();
    processClone(clone, { mode: 'scramble-all', images: 'keep', seed: 1 });

    expect(clone.querySelector('#t')!.textContent).not.toBe('Jane Cooper');
    expect(clone.querySelector('#t')!.textContent!.length).toBe('Jane Cooper'.length);
    expect(clone.querySelector('nav a')!.textContent).toBe('Overview');
    expect(clone.querySelector('.acct')!.textContent).not.toContain('GB29');
    expect((clone.querySelector('#email') as HTMLInputElement).value).toMatch(/^•+$/);
    expect((clone.querySelector('#pw') as HTMLInputElement).value).toBe('');
    // The live page is untouched.
    expect(live.querySelector('#t')!.textContent).toBe('Jane Cooper');
    expect(live.querySelector('[data-ensure-cap]')).toBeNull();
    live.remove();
  });

  it('in visible mode leaves text alone but still hides passwords and redacted areas', () => {
    const live = build(`<p id="t">Jane Cooper</p><span data-ensure-redact>secret</span><input type="password" value="x">`);
    const cleanup = markForCapture(live, { redact: [], scramble: [], keep: [] });
    const clone = live.cloneNode(true) as HTMLElement;
    cleanup();
    processClone(clone, { mode: 'visible', images: 'keep', seed: 1 });
    expect(clone.querySelector('#t')!.textContent).toBe('Jane Cooper');
    expect(clone.querySelector('[data-ensure-redact]')!.textContent).not.toContain('secret');
    expect((clone.querySelector('input') as HTMLInputElement).value).toBe('');
    live.remove();
  });
});

describe('renderAll', () => {
  it('pixelates blur areas in the clean export too', () => {
    const base = document.createElement('canvas');
    base.width = 40; base.height = 20;
    const b = base.getContext('2d')!;
    for (let x = 0; x < 40; x++) { b.fillStyle = x % 2 ? '#000' : '#fff'; b.fillRect(x, 0, 1, 20); }
    const out = document.createElement('canvas');
    out.width = 40; out.height = 20;
    const ctx = out.getContext('2d', { willReadFrequently: true })!;
    const blur: Shape = { id: 'b', type: 'blur', color: '#000', width: 1, from: { x: 0, y: 0 }, to: { x: 20, y: 20 } };
    renderAll(ctx, base, [blur], { annotations: false, k: 1 });
    const px = (x: number) => ctx.getImageData(x, 5, 1, 1).data[0];
    expect(px(0)).toBe(px(1)); // pixelated: neighbours equal
    expect(px(30)).not.toBe(px(31)); // outside the blur: stripes remain
  });
});
