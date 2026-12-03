"""Regenerate the package's own icon using Pillow (only needed to edit art)."""
from pathlib import Path
from PIL import Image, ImageDraw

dst = Path(__file__).resolve().parents[1] / "src" / "Translate.Extension" / "Assets"
size = 600
im = Image.new("RGBA", (size,size))
d = ImageDraw.Draw(im)
d.rounded_rectangle((16,16,584,584), 124, fill="#15354A")
# Hand-drawn strokes for 文 and A on the two language planes.
def line(coords, color, width):
    pts=[(int(x*6),int(y*6)) for x,y in coords]
    d.line(pts, fill=color, width=width*6, joint="curve")
    r=width*3
    for x,y in (pts[0],pts[-1]):
        d.ellipse((x-r,y-r,x+r,y+r), fill=color)
white="#F2FBFD"
teal="#6AE5C7"
for points in [[(34,19),(37,24)],[(18,31),(57,31)],[(48,32),(44,43),(36,53),(20,64)],[(26,37),(31,46),(41,55),(51,61)]]:
    line(points,white,4)
line([(49,81),(63,45),(78,81)],teal,5)
line([(55,70),(72,70)],teal,4)
for name,n in (("StoreLogo",50),("Small",44),("Large",150)):
    im.resize((n,n),Image.Resampling.LANCZOS).save(dst/(name+".png"))
