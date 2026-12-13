"""Writes the forwarding stubs for hid.dll from the exports of the system copy."""
import re, subprocess, sys, glob, os
dumpbin = glob.glob(r'C:\Program Files\Microsoft Visual Studio\2022\*\VC\Tools\MSVC\*\bin\Hostx64\x64\dumpbin.exe')[0]
text = subprocess.run([dumpbin, '/nologo', '/exports', r'C:\Windows\System32\hid.dll'], capture_output=True, text=True).stdout
names = re.findall(r'^\s+\d+\s+[0-9A-F]+\s+[0-9A-F]{8}\s+([A-Za-z_]\w*)', text, re.M)
here = os.path.dirname(os.path.abspath(__file__))
asm = ['EXTERN real:QWORD', '.code'] + ['f%d PROC\n    jmp QWORD PTR [real+%d]\nf%d ENDP' % (i, i * 8, i) for i in range(len(names))] + ['END']
open(os.path.join(here, 'stubs.asm'), 'w').write('\n'.join(asm) + '\n')
open(os.path.join(here, 'names.h'), 'w').write('#define NAME_COUNT %d\nstatic const char *const names[NAME_COUNT] = {\n%s\n};\n' % (len(names), ',\n'.join('    "%s"' % n for n in names)))
open(os.path.join(here, 'hid.def'), 'w').write('LIBRARY hid\nEXPORTS\n' + ''.join('    %s=f%d\n' % (n, i) for i, n in enumerate(names)))
print(len(names), 'exports')
