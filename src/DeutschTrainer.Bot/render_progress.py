"""Render the private dashboard from JSON on stdin; PNG to stdout."""
import json
import sys
from PIL import Image, ImageDraw, ImageFont

data = json.load(sys.stdin)
im = Image.new("RGB", (1000, 1040), "#f1f5f9")
d = ImageDraw.Draw(im)
def font(size, bold=False):
    return ImageFont.truetype("/usr/share/fonts/truetype/dejavu/DejaVuSans" + ("-Bold" if bold else "") + ".ttf", size)
def text(x, y, value, size=22, color="#334155", bold=False, anchor=None):
    d.text((x,y), str(value), font=font(size,bold), fill=color, anchor=anchor)
def box(x,y,w,h):
    d.rounded_rectangle((x,y,x+w,y+h),radius=18,fill="white")
def pct(n, total):
    return round(n*100/total) if total else 0
s = data["summary"]
ratings = data["ratings"]
text(36,26,"DEUTSCH TRAINER",22,"#2563eb",True)
text(36,58,"Your learning progress",38,"#0f172a",True)
text(964,68,f'{data["days"]} DAYS',22,"#64748b",True,anchor="ra")
for i,(label,value) in enumerate([
    ("INTRODUCED",f'{s["learned"]}/{s["cards"]}'),
    ("DUE + RETRY",f'{s["due"]} + {s["pendingRetries"]}'),("STREAK",f'{s["streak"]} days'),
    ("TOTAL REVIEWS",data["totalReviews"])]):
    x=36+i*236
    box(x,125,220,100)
    text(x+15,141,label,15,"#64748b",True)
    text(x+15,174,value,30,"#0f172a",True)
box(36,245,928,265)
text(57,262,"Daily practice",26,"#0f172a",True)
text(57,299,"New cards",17,"#2563eb",True)
text(190,299,"Repeat reviews",17,"#0d9488",True)
def bars(rows,x,y,w,h,mode):
    mx=max(1,max((r["reviews"] if mode=="activity" else r["count"]) for r in rows))
    base=y+h
    for t in range(3):
        gy=base-h*t/2
        d.line((x,gy,x+w,gy),fill="#e2e8f0",width=1)
    step=w/len(rows)
    width=min(60,step*.70)
    for i,r in enumerate(rows):
        xx=x+i*step+(step-width)/2
        val=r["reviews"] if mode=="activity" else r["count"]
        first=r["newCards"] if mode=="activity" else val
        bh=h*val/mx
        fh=h*first/mx
        if val:
            d.rectangle((xx,base-bh,xx+width,base),fill="#0d9488" if mode=="activity" else "#6366f1")
            if mode=="activity" and first:
                d.rectangle((xx,base-fh,xx+width,base),fill="#2563eb")
        if len(rows)<=7 and val:
            text(xx+width/2,base-bh-4,val,16,"#334155",True,anchor="mb")
        if len(rows)<=7 or i%5==0 or i==len(rows)-1:
            if len(rows)>7 and i==len(rows)-1 and i%5<3:
                continue
            text(xx+width/2,base+9,r["day"][5:],14,"#64748b",anchor="mt")
    if not any((r["reviews"] if mode=="activity" else r["count"]) for r in rows):
        text(x+w/2,y+h/2,"No activity yet" if mode=="activity" else "No scheduled cards",20,"#64748b",anchor="mm")
bars(data["activity"],65,345,870,119,"activity")
box(36,530,456,240)
text(56,548,"Recall ratings",25,"#0f172a",True)
total=ratings["total"]
recall=ratings["recallPercent"]
text(56,587,"No reviews yet" if recall is None else f"{recall:.0f}% self-rated recall",22,"#0f172a",True)
x=56
for key,color in [("again","#ef4444"),("hard","#f59e0b"),("good","#16a34a"),("easy","#2563eb")]:
    if total and ratings[key]:
        w=416*ratings[key]/total
        d.rectangle((x,625,x+w,649),fill=color)
        x+=w
if not total:
    d.rounded_rectangle((56,625,472,649),radius=7,fill="#e2e8f0")
for i,(key,color) in enumerate([("again","#ef4444"),("hard","#f59e0b"),("good","#16a34a"),("easy","#2563eb")]):
    xx=56+(i%2)*210; yy=670+(i//2)*35
    d.ellipse((xx,yy+4,xx+14,yy+18),fill=color)
    text(xx+23,yy,f'{key.title()}  {ratings[key]}',18)
box(508,530,456,240)
text(528,548,"Deck coverage",25,"#0f172a",True)
for i,(key,label,color) in enumerate([("sentences","Sentences","#2563eb"),("vocabulary","Vocabulary","#0d9488")]):
    c=data[key]; yy=597+i*80
    text(528,yy,label,20,"#334155",True)
    text(944,yy,f'{c["introduced"]}/{c["total"]}',19,"#334155",True,anchor="ra")
    d.rounded_rectangle((528,yy+32,944,yy+50),radius=8,fill="#e2e8f0")
    if c["total"] and c["introduced"]:
        d.rounded_rectangle((528,yy+32,528+416*c["introduced"]/c["total"],yy+50),radius=8,fill=color)
box(36,790,928,214)
text(57,807,"Upcoming reviews",25,"#0f172a",True)
text(57,842,"Scheduled cards only; overdue and pending retries excluded.",17,"#64748b")
bars(data["upcoming"],65,890,870,73,"due")
im.save(sys.stdout.buffer,format="PNG")
