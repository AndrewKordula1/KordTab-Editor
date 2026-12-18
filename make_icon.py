# KordTab icon: white tab sheet on green cover. Original artwork.
from PIL import Image, ImageDraw, ImageFont, ImageFilter
import os
S=1024; GREEN=(6,162,132,255); INK=(45,45,45,255); WHITE=(246,246,244,255); FAINT=(205,205,205,255)
def font(n): return ImageFont.truetype("/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",n)
def num(d,x,y,t,fg,size):
    f=font(size); b=d.textbbox((0,0),t,font=f); w=b[2]-b[0]; h=b[3]-b[1]
    d.rectangle([x-w/2-16,y-size*.68,x+w/2+16,y+size*.68],fill=WHITE)
    d.text((x-w/2-b[0],y-h/2-b[1]),t,font=f,fill=fg)
def draw(size):
    small=size<=32; tiny=size<=16
    img=Image.new("RGBA",(S,S),(0,0,0,0))
    if not small:
        sh=Image.new("RGBA",(S,S),(0,0,0,0)); d=ImageDraw.Draw(sh)
        d.rounded_rectangle([170,78,866,982],34,fill=(0,0,0,90))
        img.alpha_composite(sh.filter(ImageFilter.GaussianBlur(18)))
    d=ImageDraw.Draw(img)
    d.rounded_rectangle([200,92,866,964],34,fill=GREEN)
    d.rounded_rectangle([158,60,824,932],32,fill=WHITE)
    lx,rx=224,758
    if tiny:
        ys=[280+i*115 for i in range(5)]
        for y in ys: d.line([lx,y,rx,y],fill=INK,width=26)
        d.line([lx,ys[0],lx,ys[-1]],fill=INK,width=30)
        num(d,560,ys[2],"3",GREEN,150)
    elif small:
        d.text((lx,110),"TAB",font=font(96),fill=INK)
        ys=[330+i*92 for i in range(6)]
        for y in ys: d.line([lx,y,rx,y],fill=INK,width=18)
        d.line([lx,ys[0],lx,ys[-1]],fill=INK,width=24)
        for fx,yi,t,c in [(.18,5,"0",INK),(.58,2,"3",GREEN),(.88,1,"5",INK)]:
            num(d,lx+(rx-lx)*fx,ys[yi],t,c,105)
    else:
        d.text((lx,122),"TAB",font=font(70),fill=INK)
        ys=[290+i*74 for i in range(6)]
        for y in ys: d.line([lx,y,rx,y],fill=INK,width=9)
        d.line([lx,ys[0],lx,ys[-1]],fill=INK,width=13)
        d.line([(lx+rx)//2,ys[0],(lx+rx)//2,ys[-1]],fill=(200,200,200,255),width=7)
        for fx,yi,t,c in [(.14,5,"0",INK),(.34,3,"2",INK),(.62,2,"3",GREEN),(.86,1,"5",INK),(.62,5,"3",INK)]:
            num(d,lx+(rx-lx)*fx,ys[yi],t,c,72)
        y2=ys[-1]+110
        for i in range(6): d.line([lx,y2+i*24,rx,y2+i*24],fill=FAINT,width=6)
    # scale so longest artwork dimension = 87% canvas (orig height 904/1024=88.3, shadow extra)
    # crop shadow influence by using known box
    art=img.crop((120,40,900,1000))  # 780x960 incl shadow margin
    target=int(S*0.90)  # incl shadow -> artwork ~87%
    scale=target/960; art=art.resize((int(780*scale),target),Image.LANCZOS)
    out=Image.new("RGBA",(S,S),(0,0,0,0)); out.alpha_composite(art,((S-art.width)//2,(S-target)//2))
    return out.resize((size,size),Image.LANCZOS)
if __name__=="__main__":
    root=os.path.dirname(os.path.abspath(__file__))
    for sz in (16,24,32,48,64,128,256,512):
        p=f"{root}/Assets/hicolor/{sz}x{sz}/apps"; os.makedirs(p,exist_ok=True)
        draw(sz).save(f"{p}/kordtab.png")
    draw(512).save(f"{root}/Assets/AppIcon.png")
    imgs=[draw(s) for s in (256,128,64,48,32,24,16)]
    imgs[0].save(f"{root}/Assets/AppIcon.ico",append_images=imgs[1:])
    print("icons done")
