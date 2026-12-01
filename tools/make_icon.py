"""Gera assets/icon.ico e assets/icon.png do DeepUninstaller."""
from PIL import Image, ImageDraw, ImageFilter
import os, sys

S = 1024
out = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "assets")
os.makedirs(out, exist_ok=True)

def lerp(a, b, t): return tuple(int(a[i] + (b[i] - a[i]) * t) for i in range(3))
A, B = (99, 102, 241), (8, 145, 178)  # índigo -> ciano (AccentA/AccentB do Theme.xaml)

# fundo: gradiente diagonal
grad = Image.new("RGB", (S, S))
px = grad.load()
for y in range(S):
    for x in range(S):
        px[x, y] = lerp(A, B, (x + y) / (2 * S - 2))
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle((0, 0, S - 1, S - 1), radius=230, fill=255)
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
img.paste(grad, (0, 0), mask)

# brilho suave no topo
glow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
ImageDraw.Draw(glow).ellipse((-200, -520, S + 200, 420), fill=(255, 255, 255, 0))
img = Image.alpha_composite(img, Image.composite(glow, Image.new("RGBA", (S, S), (0, 0, 0, 0)), mask))

# glifo: anel "profundo" aberto embaixo + seta descendo
g = Image.new("RGBA", (S, S), (0, 0, 0, 0))
d = ImageDraw.Draw(g)
W = (255, 255, 255, 255)
c, r, t = S // 2, 300, 62
d.arc((c - r, c - r - 30, c + r, c + r - 30), start=125, end=415, fill=W, width=t)
# pontas arredondadas do arco
import math
for ang in (125, 415):
    a = math.radians(ang)
    rr = r - t / 2
    x, y = c + rr * math.cos(a), (c - 30) + rr * math.sin(a)
    d.ellipse((x - t / 2, y - t / 2, x + t / 2, y + t / 2), fill=W)
# seta
d.rounded_rectangle((c - t / 2, c - 190, c + t / 2, c + 150), radius=t // 2, fill=W)
d.line((c - 150, c + 20, c, c + 170), fill=W, width=t, joint="curve")
d.line((c + 150, c + 20, c, c + 170), fill=W, width=t, joint="curve")
for px_, py_ in ((c - 150, c + 20), (c + 150, c + 20), (c, c + 170)):
    d.ellipse((px_ - t / 2, py_ - t / 2, px_ + t / 2, py_ + t / 2), fill=W)

# sombra do glifo
sh = Image.new("RGBA", (S, S), (0, 0, 0, 0))
sh.paste((8, 20, 50, 110), (0, 14), g.split()[3])
sh = sh.filter(ImageFilter.GaussianBlur(18))
img = Image.alpha_composite(img, sh)
img = Image.alpha_composite(img, g)

img.resize((512, 512), Image.LANCZOS).save(os.path.join(out, "icon.png"))
sizes = [16, 24, 32, 48, 64, 128, 256]
img.save(os.path.join(out, "icon.ico"), format="ICO", sizes=[(s, s) for s in sizes])
print("ok")
