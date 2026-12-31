"""Read Objective-C metadata without loading the native libraries."""
import re
import subprocess
import sys
from pathlib import Path


def class_names(lines):
    names = set()
    in_classes = False
    for line in lines:
        if line.startswith('Contents of '):
            in_classes = ',__objc_classlist)' in line
        if in_classes:
            match = re.fullmatch(r'        name\s+0x[0-9a-fA-F]+\s+(\w+)\s*', line)
            if match:
                names.add(match[1])
    if not names:
        raise ValueError('Cannot verify Objective-C class definitions')
    return names


def classes(library):
    with subprocess.Popen(['/usr/bin/otool', '-arch', 'arm64', '-ov', str(library)],
                          text=True, errors='replace', stdout=subprocess.PIPE) as tool:
        names = class_names(tool.stdout)
        if tool.wait():
            raise ValueError('Cannot inspect ' + str(library))
        return names


def verify(app):
    contents = app / 'Contents'
    framework = 'Chromium Embedded Framework'
    avalonia = classes(contents / 'MacOS/libAvaloniaNative.dylib')
    chromium = classes(contents / 'Frameworks' / (framework + '.framework') / framework)
    duplicates = sorted(avalonia & chromium)
    if duplicates:
        raise SystemExit('Incompatible Objective-C definitions: ' + ', '.join(duplicates))
    print('No duplicate class names detected between Avalonia and CEF')


if __name__ == '__main__':
    verify(Path(sys.argv[1]))
