"""Cut Inter and Geist Mono into the single weights the app embeds.

  uv run --with fonttools python windows/scripts/cut-fonts.py <folder with Inter.ttf and GeistMono.ttf> windows/app/DiskMap.App/Assets/Fonts

WPF can't set the axes of a variable font, so each weight is a file of its own. "Inter Display" is
Inter at its largest optical size, as SF switches to SF Display for big type. Build-time only.
"""
import sys
from fontTools.ttLib import TTFont
from fontTools.varLib import instancer
src,out=sys.argv[1],sys.argv[2]
def show(p):
    f=TTFont(p); n=f['name']
    print(p.split('/')[-1],[ (a.axisTag,a.minValue,a.defaultValue,a.maxValue) for a in f['fvar'].axes], n.getDebugName(5), '|', n.getDebugName(0), '|', n.getDebugName(13), '| glyphs', f['maxp'].numGlyphs, 'upem', f['head'].unitsPerEm)
show(src+'/Inter.ttf'); show(src+'/GeistMono.ttf')
names={400:'Regular',500:'Medium',600:'SemiBold',700:'Bold'}
def cut(file,family,axes,weights):
    for w in weights:
        f=TTFont(f'{src}/{file}'); have={a.axisTag for a in f['fvar'].axes}
        f=instancer.instantiateVariableFont(f,{**{k:v for k,v in axes.items() if k in have},'wght':w},overlap=True)
        style=names[w]; n=f['name']
        ps=family.replace(' ','')+'-'+style
        for i,v in {1:family if w in(400,700) else f'{family} {style}',2:style if w in(400,700) else 'Regular',3:ps,4:f'{family} {style}',6:ps,16:family,17:style}.items():
            n.setName(v,i,3,1,0x409); n.setName(v,i,1,0,0)
        for i in (21,22,25): n.removeNames(nameID=i)
        f['OS/2'].usWeightClass=w
        fs=f['OS/2'].fsSelection & ~0b1100001; f['OS/2'].fsSelection=fs|(0x40 if w==400 else 0x20 if w==700 else 0)
        f['head'].macStyle=1 if w==700 else 0
        if 'STAT' in f: del f['STAT']
        p=f'{out}/{ps}.ttf'; f.save(p); print(ps,len(open(p,'rb').read())//1024,'KB')
cut('Inter.ttf','Inter',{'opsz':14},[400,500,600])
cut('Inter.ttf','Inter Display',{'opsz':32},[400,500,600])
cut('GeistMono.ttf','Geist Mono',{},[400,500,600])
