"""Compare offline captures to the design study and write bin/visual/comparison.html.

Requires Pillow. Never updates the references in docs/features/desktop; they are only read
(and copied into bin/visual/study so the generated page is self-contained).

Inputs, all written by VisualCaptureTests (CERCANO_CAPTURE_VISUALS=1):
  bin/visual/fixture-*.png            workspace with study-shaped fixture chats
  bin/visual/settings/*.png           Settings pages populated by SettingsFixtureSession
  bin/visual/settings-disconnected/   Settings pages with no agent session (not diffed)
"""
import html
import shutil
from pathlib import Path
from PIL import Image, ImageChops

here = Path(__file__).resolve().parent
reference = here.parents[2] / 'docs/features/desktop'
captures = here / 'bin/visual'
VIEWPORT = (1440, 860)
PAGES = [('General', 'general'), ('Cloud accounts', 'cloud-accounts'), ('Routing', 'routing'),
         ('Runtime', 'runtime'), ('Local models', 'local-models'), ('MCP', 'mcp'),
         ('Appearance', 'appearance'), ('Token metrics', 'token-metrics'), ('Context', 'context')]

# (title, design reference, populated capture, caveat)
rows = [('Workspace', 'workspace.png', 'fixture-workspace.png',
         'Study-shaped fixture chats, pins, recents and transcript.'),
        ('Workspace — Daylight', 'daylight.png', 'fixture-daylight.png',
         'Same fixture data in the Daylight palette.')]
for label, stem in PAGES:
    for suffix, theme in (('', ''), ('-daylight', ' — Daylight')):
        rows.append((label + theme, f'settings/{stem}{suffix}.png', f'settings/{stem}{suffix}.png',
                     'Production page populated by the deterministic offline fixture (SettingsFixtureSession). '
                     'Values are representative examples, not the study\'s exact sample text.'))

studies = sorted(p.relative_to(reference).as_posix() for p in (reference / 'settings').glob('*.png'))
expected = sorted(design for _, design, _, _ in rows if design.startswith('settings/'))
if studies != expected:
    raise ValueError(f'Study references do not match the nine pages in both themes: {studies}')

missing = [actual for _, _, actual, _ in rows if not (captures / actual).is_file()]
if missing:
    raise FileNotFoundError('Missing captures; run the capture tests first: ' + ', '.join(missing))


def changed(design: Path, actual: Path, diff: Path) -> int:
    with Image.open(design) as study, Image.open(actual) as shot:
        if study.size != VIEWPORT or shot.size != VIEWPORT:
            raise ValueError(f'{actual}: unexpected viewport {study.size}, {shot.size}')
        r, g, b = ImageChops.difference(study.convert('RGB'), shot.convert('RGB')).split()
        mask = ImageChops.lighter(ImageChops.lighter(r, g), b)
        mask.save(diff)
        return VIEWPORT[0] * VIEWPORT[1] - mask.histogram()[0]


study_copy = captures / 'study'
sections = []
for title, design, actual, caveat in rows:
    (study_copy / design).parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(reference / design, study_copy / design)
    diff = (captures / actual).with_suffix('.diff.png')
    count = changed(reference / design, captures / actual, diff)
    print(actual, count, 'changed pixels')
    sections.append(f'''<section>
  <h2>{html.escape(title)}</h2>
  <p class="caveat">{html.escape(caveat)} {count:,} of {VIEWPORT[0] * VIEWPORT[1]:,} pixels differ
     (<a href="{html.escape(diff.relative_to(captures).as_posix())}">diff mask</a>).</p>
  <div class="pair">
    <div class="pane design"><div class="label">Design (study)</div><img src="study/{html.escape(design)}" alt=""/></div>
    <div class="pane actual"><div class="label">Actual (production)</div><img src="{html.escape(actual)}" alt=""/></div>
  </div>
</section>''')

for extra, title, caveat in (('fixture-preview.png', 'Preview pane — two images open as tabs, with a task tab',
                              'Interactive fixture state; the study has no matching reference, so no diff.'),
                             ('fixture-preview-daylight.png', 'Preview pane — Daylight',
                              'Interactive fixture state; the study has no matching reference, so no diff.'),
                             ('live-preview.png', 'Preview pane — live agent, real image',
                              'Optional live capture from LivePreviewTests (not fixture data, not regenerated here); no diff.')):
    if (captures / extra).is_file():
        sections.append(f'''<section>
  <h2>{html.escape(title)}</h2>
  <p class="caveat">{html.escape(caveat)}</p>
  <div class="pair">
    <div class="pane design"><div class="label">Design (study)</div><img src="study/workspace.png" alt=""/></div>
    <div class="pane actual"><div class="label">Actual (production)</div><img src="{extra}" alt=""/></div>
  </div>
</section>''')

disconnected = captures / 'settings-disconnected'
links = [f'<a href="settings-disconnected/{stem}{suffix}.png">{html.escape(label)}{theme}</a>'
         for label, stem in PAGES for suffix, theme in (('', ''), ('-daylight', ' (Daylight)'))
         if (disconnected / f'{stem}{suffix}.png').is_file()]
disconnected_note = (f'<p class="note">Disconnected-state captures (no agent session) are kept separately in '
                     f'<code>settings-disconnected/</code> and are not compared to the design: {" · ".join(links)}</p>'
                     if links else '')

page = f'''<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<title>Cercano Desktop — Design vs Actual</title>
<style>
  :root {{ color-scheme: dark; }}
  * {{ box-sizing: border-box; }}
  body {{ margin: 0; background: #141414; color: #f2e8d9; font: 15px/1.5 -apple-system, "Helvetica Neue", sans-serif; }}
  a {{ color: #7fb8c4; }}
  header {{ padding: 28px 32px 10px; }}
  h1 {{ margin: 0 0 6px; font-size: 22px; color: #ffb84d; }}
  header p {{ margin: 3px 0; color: #b8b8a8; max-width: 960px; }}
  header .note {{ color: #7fb8c4; }}
  main {{ padding: 8px 32px 48px; }}
  section {{ margin: 34px 0 12px; }}
  h2 {{ font-size: 16px; margin: 0 0 4px; color: #ea8212; font-family: Menlo, Consolas, monospace; }}
  p.caveat {{ margin: 0 0 14px; color: #8f8f80; font-size: 13px; }}
  .pair {{ display: flex; gap: 14px; align-items: flex-start; }}
  .pane {{ flex: 1 1 50%; min-width: 0; }}
  .pane .label {{ font-family: Menlo, Consolas, monospace; font-size: 12px; margin-bottom: 6px; }}
  .design .label {{ color: #2ea8bc; }}
  .actual .label {{ color: #b7a6e0; }}
  .pane img {{ width: 100%; height: auto; display: block; border: 1px solid #333; border-radius: 6px; background: #000; }}
</style>
</head>
<body>
<header>
  <h1>Cercano Desktop — Design vs Actual</h1>
  <p>Each row pairs the design study reference (<span style="color:#2ea8bc">left</span>) with a headless capture
     of the production client (<span style="color:#b7a6e0">right</span>). Both render at 1440×860.
     Generated by <code>compare_visuals.py</code>; references are read-only.</p>
  <p class="note">Workspace and Settings rows use deterministic offline fixtures, so every Settings page is
     shown populated. Content values are representative and may differ from the study's sample text;
     compare layout, typography, spacing and colors.</p>
  {disconnected_note}
</header>
<main>
{chr(10).join(sections)}
</main>
</body>
</html>
'''
(captures / 'comparison.html').write_text(page, encoding='utf-8')
print('wrote', captures / 'comparison.html')
