// D-29. Refined Song-dynasty seasonal shanshui renderer at 2x.
// Render once per season/theme, never per frame.
// Each term sets a crest, relative relief, waterline and a seasonal motif.
const studies=[
  [.84,.80,.71,'frost'],  [.91,.91,.76,'ice'],     // 小寒 大寒
  [.75,.52,.70,'buds'],   [.60,.48,.69,'rain'],    // 立春 雨水
  [.90,.65,.74,'birds'],  [.74,.58,.72,'sails'],   // 惊蛰 春分
  [.82,.63,.71,'rain'],   [.95,.52,.76,'willow'],  // 清明 谷雨
  [.66,.65,.70,'reeds'],  [.80,.57,.75,'sails'],   // 立夏 小满
  [.94,.73,.72,'grain'],  [.87,.64,.76,'sun'],     // 芒种 夏至
  [.71,.58,.70,'rain'],   [.93,.78,.73,'birds'],   // 小暑 大暑
  [.78,.60,.74,'grain'],  [.67,.69,.70,'sails'],   // 立秋 处暑
  [.91,.62,.76,'reeds'],  [.79,.56,.71,'moon'],    // 白露 秋分
  [.86,.71,.74,'birds'],  [.70,.73,.71,'frost'],   // 寒露 霜降
  [.95,.82,.76,'pine'],   [.65,.72,.69,'snow'],    // 立冬 小雪
  [.88,.87,.74,'snow'],   [.78,.65,.70,'sun']      // 大雪 冬至
]
// [dayInk, nightInk, warmAccent, dayMist, nightMist]
const palettes=[
  ['#4e7267','#8db0a3','#b58068','#f2f5f2','#161d24'], // spring, celadon
  ['#366360','#7aa8a3','#a48554','#f0f5f4','#151d23'], // summer, malachite
  ['#735e4a','#baa38b','#a95936','#f6f3ee','#1a1b20'], // autumn, umber
  ['#435a6c','#8ea5b6','#aa714d','#f2f5f7','#151a21']  // winter, slate
]

export function paintLandscape(canvas,index,dark,view) {
  const rail=view==='rail'
  const ctx=canvas.getContext('2d')
  if (!ctx) return
  const w=canvas.width/2,h=canvas.height/2
  const season=Math.floor(((index+22)%24)/6)
  const [day,night,ochre,dayMist,nightMist]=palettes[season]
  const ink=dark?night:day
  const mistTone=dark?nightMist:dayMist
  const light=dark?'#cdd6de':'#fffdf8'
  const [peak,relief,level,motif]=studies[index]
  const water=h*level,summer=season===1,winter=season===3
  let seed=2741+index*109+(rail?233:0)
  function random() {
    seed=(Math.imul(seed,1664525)+1013904223)>>>0
    return seed/4294967296
  }
  ctx.setTransform(2,0,0,2,0,0)
  ctx.clearRect(0,0,w,h)
  ctx.lineJoin=ctx.lineCap='round'

  function begin(x,y) {
    ctx.beginPath()
    ctx.moveTo(x,y)
  }
  function stroke(color,width,alpha) {
    ctx.strokeStyle=color
    ctx.globalAlpha=alpha
    ctx.lineWidth=width
    ctx.stroke()
  }
  function dot(x,y,r,color,alpha) {
    ctx.beginPath()
    ctx.arc(x,y,r,0,2*Math.PI)
    ctx.fillStyle=color
    ctx.globalAlpha=alpha
    ctx.fill()
  }

  // Faceted Song-dynasty ridge silhouettes: smooth organic crags without noisy pixel jitter,
  // paired with soft washed shadow planes and an atmospheric cloud veil at the mountain foot.
  function ridge(center,base,amplitude,span,depth,{folds=false,crest=false,veil=0}={}) {
    const phases=Array.from({length:5},()=>random()*Math.PI*2)
    const edge=[]
    const profile=x=>{
      const at=(x/w-center)/span
      const t=Math.abs(at)
      let height=.88*Math.exp(-Math.pow(t,1.32)*1.65)+.06
      for(let k=0;k<phases.length;k++)
        height+=Math.sin(phases[k]+at*4.4*(2**k))*.11/(1.85**k)
      return base-amplitude*Math.max(.01,height)*Math.exp(-at*at*.14)
    }
    const minY=base-amplitude*1.18
    const wash=ctx.createLinearGradient(0,minY,0,base+4)
    wash.addColorStop(0,ink)
    wash.addColorStop(.58,ink+'94')
    wash.addColorStop(1,ink+'00')
    begin(0,base+6)
    for(let x=0;x<=w;x++) {
      const y=profile(x)
      edge.push(y)
      ctx.lineTo(x,y)
    }
    ctx.lineTo(w,base+6)
    ctx.closePath()
    ctx.fillStyle=wash
    ctx.globalAlpha=depth
    ctx.fill()

    // Restrained axe-cut diagonal ink wash facets (no harsh random hairlines)
    if (folds) {
      ctx.save()
      ctx.clip()
      const step=Math.max(4,Math.round(w/110))
      for(let x=step;x<w-step;x+=step) {
        const y=edge[x]
        const slope=edge[Math.min(w,x+2)]-edge[Math.max(0,x-2)]
        const tall=base-y
        if (slope>0.18 && tall>14) {
          const len=tall*(.34+random()*.32)
          const fg=ctx.createLinearGradient(x,y,x+len*.38,y+len)
          fg.addColorStop(0,ink)
          fg.addColorStop(.65,ink+'55')
          fg.addColorStop(1,ink+'00')
          ctx.fillStyle=fg
          ctx.globalAlpha=depth*.22
          begin(x,y)
          ctx.lineTo(x+step*1.4,y+4)
          ctx.lineTo(x+len*.44,y+len)
          ctx.lineTo(x+len*.18,y+len)
          ctx.closePath()
          ctx.fill()
        }
      }
      ctx.restore()
    }

    // Subtle snow or moonlit mist rim along foreground crests
    if (crest) {
      begin(0,edge[0])
      for(let x=2;x<=w;x+=2) ctx.lineTo(x,edge[x])
      stroke(light,dark?.85:1.15,dark?.20:(motif==='snow'||motif==='frost'?.62:.34))
    }

    // Atmospheric mist veil softening the valley floor between ranges
    if (veil>0) {
      const mist=ctx.createLinearGradient(0,base-veil,0,base+10)
      mist.addColorStop(0,mistTone+'00')
      mist.addColorStop(.68,mistTone+(dark?'96':'b8'))
      mist.addColorStop(1,mistTone+'00')
      ctx.globalAlpha=1
      ctx.fillStyle=mist
      ctx.fillRect(0,base-veil,w,veil+12)
    }
    return edge
  }

  // D-29. Keep upper 60% serene and luminous so frosted glass never looks smudged.
  // Gentle atmospheric silhouettes along the lower horizon lend seasonal tint behind glass.
  if (view==='terrain') {
    ridge(1-peak*.82,h*.90,h*relief*.28,.44,dark?.24:.15,{veil:h*.08})
    ridge(peak,h*1.06,h*relief*.36,.40,dark?.32:.22)
    return ink
  }

  function pine(x,y,r) {
    begin(x,y)
    ctx.lineTo(x-.5,y-r)
    stroke(ink,.6,.5)
    for(let i=1;i<5;i++) {
      const a=y-r+i*r/6,b=r*(.09+i*.042)
      begin(x-.5,a-1)
      ctx.quadraticCurveTo(x+b,a+1.8,x+b*.85,a+b*.45)
      ctx.quadraticCurveTo(x,a+1,x-b,a+b*.55)
      ctx.lineTo(x-.5,a-1)
      ctx.fillStyle=ink
      ctx.globalAlpha=.46
      ctx.fill()
      if (motif==='snow') stroke(light,.65,.68)
    }
  }

  // Restrained sun or moon halo
  if (!rail && !['rain','snow','frost','ice'].includes(motif)) {
    const cx=w*(.30+(index%5)*.055),cy=water*.48
    const size=motif==='moon'||motif==='sun'?13:8.5
    const glow=ctx.createRadialGradient(cx,cy,size*.3,cx,cy,size*3.4)
    glow.addColorStop(0,(dark?'#e8d9bd':ochre)+'38')
    glow.addColorStop(1,(dark?'#e8d9bd':ochre)+'00')
    ctx.globalAlpha=1
    ctx.fillStyle=glow
    ctx.fillRect(cx-size*3.5,cy-size*3.5,size*7,size*7)
    dot(cx,cy,size,dark?'#dfd0b2':ochre,.42)
  }

  // Layered Song-dynasty composition: distant haze -> mid faceted peaks -> framing shoulder
  const mountain=rail ? 1-peak*.77:peak
  const scale=rail ? .88:1
  ridge(.52,water-16,h*relief*.34*scale,.62,.16,{veil:h*.11})
  ridge(rail?.88:.08,water-6,h*relief*.48*scale,.35,.28,{folds:true,veil:h*.09})
  ridge(mountain,water+2,h*relief*.74*scale,.34,.44,{folds:true,crest:true,veil:h*.07})
  const near=ridge(rail?.11:.96,water+9,h*relief*.48*scale,.24,.54,{folds:true,crest:true})

  if (winter || motif==='pine' || motif==='frost' || summer) {
    for(let i=0;i<(rail?14:30);i++) {
      const dx=Math.floor(random()**1.55*w*.20)
      const x=rail?dx:w-dx
      pine(x,near[x]+1.5+random()*2,3+random()**2*(rail?13:11))
    }
  }

  // Calm water reflections along the lower margin
  for(let i=0;i<w*.14;i++) {
    const x=random()*w,y=water+(h-water)*random()**1.8
    begin(x,y)
    ctx.lineTo(x+4+random()**2*(motif==='ice'?88:32),y)
    stroke(ink,random()*.6+.24,.07+random()*.20)
  }

  if (motif==='sails' || motif==='sun' || motif==='moon') {
    const x=w*(rail?.56:.40),y=water+9
    begin(x-11,y)
    ctx.quadraticCurveTo(x,y+1.8,x+10,y-1)
    ctx.lineTo(x+5.5,y+2)
    ctx.lineTo(x-8,y+2)
    ctx.fillStyle=ink
    ctx.globalAlpha=.62
    ctx.fill()
    if (motif==='sails') {
      begin(x,y)
      ctx.lineTo(x,y-15)
      ctx.quadraticCurveTo(x+6.5,y-9,x+5.5,y-3.5)
      ctx.lineTo(x,y-2.5)
      ctx.fill()
    }
  }

  if (motif==='birds' || motif==='willow' || motif==='buds') {
    for(let i=0;i<5;i++) {
      const x=w*(rail?.60:.52)+i*13
      const y=water*.52+Math.abs(2-i)*5.5+random()*6,r=2+random()*3.5
      begin(x-r,y-1.8)
      ctx.quadraticCurveTo(x-1,y-1.8,x,y+1)
      ctx.quadraticCurveTo(x+1,y-1.8,x+r,y-2.6)
      stroke(ink,1.0,.68)
    }
  }

  if (['reeds','grain','frost','buds','willow'].includes(motif)) {
    const n=motif==='buds'?9:28
    for(let i=0;i<n;i++) {
      const x=w*(rail?.05:.91)+random()*w*.09
      const y=h-(random()*.55+.32)*(h-water+26)
      const tip=x-(6+random()*20)
      begin(x,h)
      ctx.quadraticCurveTo(x,h-34,tip,y)
      stroke(ink,.5+random()*.45,.26+random()*.30)
      if (motif==='grain' || motif==='willow') {
        begin(tip,y)
        ctx.quadraticCurveTo(tip-4,y-5.5,tip-12,y-7.5)
        stroke(motif==='grain'?ochre:ink,.9+random()*1.6,.58)
      } else if (motif==='buds') dot(tip,y,2.0,ochre,.76)
      else if (motif==='frost') dot(tip,y,1.5,light,.86)
    }
  }

  if (motif==='snow' || motif==='rain') {
    for(let i=0;i<w*.24;i++) {
      const x=random()*w,y=water*.18+random()*water*.82
      if (motif==='snow') dot(x,y,.35+random()*1.1,light,.22+random()*.42)
      else {
        begin(x,y)
        ctx.lineTo(x-2.5,y+5+random()*10)
        stroke(ink,.45,.08+random()*.14)
      }
    }
  }

  // Softly dissolve top and bottom paper margins so the scroll breathes cleanly
  const fade=ctx.createLinearGradient(0,0,0,h)
  for(const [at,color] of [[0,'#0000'],[.24,'#000'],[.82,'#000'],[1,'#0000']])
    fade.addColorStop(at,color)
  ctx.globalCompositeOperation='destination-in'
  ctx.globalAlpha=1
  ctx.fillStyle=fade
  ctx.fillRect(0,0,w,h)
  ctx.globalCompositeOperation='source-over'
}
