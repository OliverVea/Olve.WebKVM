// The approved mock's component styles, shared by the panel's components. The colour tokens (--bg, --surface, …)
// are set on :root in index.html, light and dark, and reach every shadow root.

export const base = `
  :host { display: block; }
  * { box-sizing: border-box; }
  h1, h2, h3 { font-family: var(--font-head); margin: 0; text-wrap: balance; }
  .tnum { font-variant-numeric: tabular-nums; }
  a { color: var(--accent); }
  section > h2 {
    font-size: .78rem; text-transform: uppercase; letter-spacing: .08em; color: var(--faint);
    margin-bottom: 10px; font-weight: 600;
  }
  .stack { display: flex; flex-direction: column; gap: 14px; }
  .card { background: var(--surface); border: 1px solid var(--line); border-radius: var(--radius); padding: 16px; }
  .pill {
    display: inline-flex; align-items: center; gap: 6px; font-size: .74rem; font-weight: 600; padding: 4px 10px;
    border-radius: 999px; border: 1px solid transparent; white-space: nowrap;
  }
  .pill .d { width: 7px; height: 7px; border-radius: 50%; }
  .pill.on { color: var(--good); background: color-mix(in srgb, var(--good) 14%, transparent); }
  .pill.on .d { background: var(--good); }
  .pill.off { color: var(--faint); background: color-mix(in srgb, var(--faint) 16%, transparent); }
  .pill.off .d { background: var(--faint); }
  .pill.busy { color: var(--busy); background: color-mix(in srgb, var(--busy) 15%, transparent); }
  .pill.busy .d { background: var(--busy); }
  .pill.warn { color: var(--warn); background: color-mix(in srgb, var(--warn) 15%, transparent); }
  .pill.warn .d { background: var(--warn); }
  .prof { display: flex; flex-direction: column; gap: 8px; }
  .prow {
    display: flex; align-items: center; justify-content: space-between; gap: 10px; padding: 11px 13px;
    border: 1px solid var(--line); border-radius: 11px; background: var(--surface-2);
  }
  .prow .meta { min-width: 0; }
  .prow .pn { font-weight: 600; font-family: var(--font-head); }
  .prow .pd { font-size: .76rem; color: var(--muted); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .apply {
    appearance: none; cursor: pointer; font: inherit; font-weight: 600; font-size: .82rem; color: var(--accent-ink);
    background: var(--accent); border: none; border-radius: 9px; padding: 8px 14px; white-space: nowrap;
  }
  .apply:active { transform: translateY(1px); }
  .apply:focus-visible, .ghost:focus-visible, .link:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
  .apply:disabled { opacity: .45; cursor: default; }
  .hp { font-size: .68rem; font-weight: 600; color: var(--good); margin-left: 6px; }
  .warn-ic { width: 18px; height: 18px; color: var(--warn); flex: none; display: inline-block; vertical-align: -3px; }
  .pn .warn-ic { width: 15px; height: 15px; margin-left: 6px; }
  .ghost {
    background: transparent; color: var(--accent); border: 1px dashed var(--line); font: inherit; font-weight: 600;
    font-size: .82rem; cursor: pointer; border-radius: 9px; padding: 8px 14px; width: 100%; margin-top: 2px;
    display: block; text-align: center; text-decoration: none;
  }
  .note { margin: 10px 0 0; font-size: .8rem; color: var(--warn); }
  .empty-note { margin: 0; font-size: .84rem; color: var(--muted); }
  .link {
    appearance: none; background: none; border: none; padding: 0; font: inherit; font-weight: 600; color: var(--accent);
    cursor: pointer; text-decoration: none;
  }
  .field { display: flex; flex-direction: column; gap: 4px; font-size: .78rem; color: var(--muted); font-weight: 500; }
  input[type="text"], input[type="number"], input:not([type]), select {
    font: inherit; font-size: .9rem; color: var(--fg); background: var(--surface-2); border: 1px solid var(--line);
    border-radius: 9px; padding: 8px 10px; min-width: 0; width: 100%;
  }
  input:focus-visible, select:focus-visible { outline: 2px solid var(--accent); outline-offset: 1px; }
  @media (prefers-reduced-motion: reduce) { * { transition: none !important; animation: none !important; } }
`;
