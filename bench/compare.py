import sys, subprocess, tempfile, os
from PIL import Image, ImageChops, ImageStat
ref, cand = sys.argv[1], sys.argv[2]
d = tempfile.mkdtemp()
for n, f in (('r', ref), ('c', cand)):
    subprocess.run(['pdftoppm', '-r', '50', '-png', f, os.path.join(d, n)], check=True)
rs = sorted(x for x in os.listdir(d) if x.startswith('r')); cs = sorted(x for x in os.listdir(d) if x.startswith('c'))
diffs = []
for a, b in zip(rs, cs):
    A = Image.open(os.path.join(d, a)).convert('L'); B = Image.open(os.path.join(d, b)).convert('L').resize(A.size)
    diffs.append(round(ImageStat.Stat(ImageChops.difference(A, B)).mean[0], 2))
print(f'pages ref={len(rs)} cand={len(cs)} meandiff/page={diffs}')
