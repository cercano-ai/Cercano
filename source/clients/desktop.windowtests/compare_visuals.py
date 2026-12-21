"""Compare offline captures to the study. Requires Pillow. Never update references."""
from pathlib import Path
from PIL import Image, ImageChops

here = Path(__file__).resolve().parent
reference = here.parents[2] / 'docs/features/desktop'
captures = here / 'bin/visual'
paths = [Path('workspace.png'), Path('daylight.png')]
paths.extend(sorted(p.relative_to(reference) for p in (reference/'settings').glob('*.png')))
if len(paths) != 20:
    raise ValueError('Expected 20 study references')
for path in paths:
    with Image.open(reference/path) as study, Image.open(captures/path) as actual:
        if study.size != actual.size or actual.size != (1440, 860):
            raise ValueError(f'{path}: unexpected viewport {study.size}, {actual.size}')
        r, g, b = ImageChops.difference(study.convert('RGB'), actual.convert('RGB')).split()
        mask = ImageChops.lighter(ImageChops.lighter(r, g), b)
        print(path, 1440 * 860 - mask.histogram()[0], 'changed pixels')
        mask.save((captures/path).with_suffix('.diff.png'))
