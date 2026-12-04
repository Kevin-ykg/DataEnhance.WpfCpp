from PIL import Image, ImageDraw
from pathlib import Path
# Original vector-style application mark: image frame + bounding box + augmentation sparkle.
S=1024
im=Image.new("RGBA",(S,S),(0,0,0,0));d=ImageDraw.Draw(im)
d.rounded_rectangle((38,38,986,986),radius=205,fill="#0B57B7")
d.rounded_rectangle((137,153,887,871),radius=86,fill="#176ACD",outline="#87BCF8",width=25)
# Image mountain silhouette and sun: dataset/image processing.
d.ellipse((260,259,356,355),fill="#A6D9FF")
d.polygon([(180,738),(391,481),(530,615),(669,415),(844,738)],fill="#83B9F1")
# Bounding box with clearly defined labelled corners.
d.rounded_rectangle((279,346,722,769),radius=12,outline="#FFFFFF",width=31)
for x,y in [(279,346),(722,346),(279,769),(722,769)]:
    d.rounded_rectangle((x-46,y-46,x+46,y+46),radius=14,fill="#FFFFFF")
# Transform/augmentation accent, high contrast at small scales.
d.ellipse((703,89,937,323),fill="#0B57B7")
d.polygon([(821,98),(851,177),(931,206),(851,236),(821,316),(791,236),(711,206),(791,177)],fill="#4DE6AE")
assets=Path(__file__).parent
im.resize((256,256),Image.Resampling.LANCZOS).save(assets/"DataEnhance.png")
im.save(assets/"DataEnhance.ico",sizes=[(16,16),(24,24),(32,32),(48,48),(64,64),(128,128),(256,256)])
