// D-29. A continuous underpainting, a close study and a long view at 2×.
// Render once per season/theme, never per frame.
// Each term sets a crest, relative relief, waterline and a seasonal detail.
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
const palettes=[
  ['#55796c','#95b6a7','#b78672'], // spring, celadon
  ['#356662','#7aa9a4','#a88b58'], // summer, malachite
  ['#79634e','#c0a88e','#aa5935'], // autumn, umber
  ['#465c70','#96abba','#af744d']  // winter, slate
]
export function paintLandscape(canvas,index,dark,view) {
  const rail=view==='rail'
  const ctx=canvas.getContext('2d')
  if (!ctx) return
  const w=canvas.width/2,h=canvas.height/2
  const season=Math.floor(((index+22)%24)/6)
  const [day,night,ochre]=palettes[season]
  const ink=dark?night:day,light=dark?'#c5ccd0':'#fffcf5'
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
  // Ridge lines use the same hand-set silhouettes at every pixel ratio.
  // Small irregularities split the brush edge; the foot dissolves into mist.
  function ridge(center,base,amplitude,span,depth) {
    const phases=Array.from({length:7},()=>random()*Math.PI*2)
    const edge=[]
    const profile=x=>{
      const at=(x/w-center)/span
      let height=.88*Math.exp(-at*at*2.1)+.1
      for(let k=0;k<phases.length;k++)
        height+=Math.sin(phases[k]+at*5*(2**k))*.16/(1.7**k)
      return base-amplitude*Math.max(.01,height)*Math.exp(-at*at*.17)
    }
    const wash=ctx.createLinearGradient(0,base-amplitude*1.3,0,base+1)
    wash.addColorStop(0,ink)
    wash.addColorStop(.64,ink+'ad')
    wash.addColorStop(1,ink+'00')
    begin(0,base)
    for(let x=0;x<=w;x++) {
      const y=profile(x)+random()*1.35
      edge.push(y)
      ctx.lineTo(x,y)
    }
    ctx.lineTo(w,base)
    ctx.closePath()
    ctx.fillStyle=wash
    ctx.globalAlpha=depth
    ctx.fill()
    ctx.save()
    ctx.clip()
    for(let i=0;i<w*.8;i++) {
      const x=Math.floor(random()*w)
      const y=edge[x],length=(base-y)*random()*.74
      begin(x,y)
      const slant=length*(.12+random()*.49)
      ctx.quadraticCurveTo(x-slant*.23,y+length*.6,x-slant,y+length)
      stroke(ink,.25+random()*.84,depth*.12)
    }
    ctx.restore()
    return edge
  }
  // D-29. A full-size underpainting runs uninterrupted behind the panes.
  // Its distant crests stay sharp in the gaps and soften behind real glass.
  if (view==='terrain') {
    ridge(.09,h*.37,h*relief*.31,.26,.45)
    ridge(.88,h*.56,h*relief*.41,.29,.43)
    ridge(1-peak*.86,h*.91,h*relief*.59,.4,.69)
    ridge(peak,h*1.19,h*relief*.75,.38,.76)
    return ink
  }
  function pine(x,y,r) {
    begin(x,y)
    ctx.lineTo(x-.7,y-r)
    stroke(ink,.65,.55)
    for(let i=1;i<6;i++) {
      const a=y-r+i*r/7,b=r*(.07+i*.035)
      begin(x-.6,a-1)
      ctx.quadraticCurveTo(x+b,a+2,x+b*.9,a+b*.5)
      ctx.quadraticCurveTo(x,a+1,x-b,a+b*.65)
      ctx.lineTo(x-.6,a-1)
      ctx.fillStyle=ink
      ctx.globalAlpha=.48
      ctx.fill()
      if (motif==='snow') stroke(light,.74,.8)
    }
  }
  if (!rail && !['rain','snow','frost','ice'].includes(motif)) {
    const size=motif==='moon' || motif==='sun' ? 14:9
    dot(w*(.30+(index%5)*.055),water*.51,size,dark?'#d8c5a2':ochre,.46)
  }
  // Set the primary massif against a lower bank, with a river between.
  const mountain=rail ? 1-peak*.77:peak
  ridge(.53,water-15,h*relief*.36,.61,.19)
  ridge(rail ? .92:.04,water-8,h*relief*.51,.34,.32)
  ridge(mountain,water+1,h*relief*.78,.35,.48)
  const near=ridge(rail ? .09:.98,water+8,h*relief*.51,.24,.56)
  if (winter || motif==='pine' || motif==='frost' || summer) {
    for(let i=0;i<(rail?17:36);i++) {
      const dx=Math.floor(random()**1.6*w*.21)
      const x=rail?dx:w-dx
      pine(x,near[x]+2+(random()*2),3+random()**2*(rail?16:13))
    }
  }
  // Fine broken horizontals are reflections, not a repeating texture.
  for(let i=0;i<w*.18;i++) {
    const x=random()*w,y=water+(h-water)*random()**2
    begin(x,y)
    ctx.lineTo(x+3+random()**2*(motif==='ice'?103:34),y)
    stroke(ink,random()*.72+.26,.08+random()*.29)
  }
  if (motif==='sails' || motif==='sun' || motif==='moon') {
    const x=w*(rail ? .57:.40),y=water+9
    begin(x-12,y)
    ctx.quadraticCurveTo(x,y+2,x+11,y-1)
    ctx.lineTo(x+6,y+2)
    ctx.lineTo(x-9,y+2)
    ctx.fillStyle=ink
    ctx.globalAlpha=.70
    ctx.fill()
    if (motif==='sails') {
      begin(x,y)
      ctx.lineTo(x,y-17)
      ctx.quadraticCurveTo(x+7,y-10,x+6,y-4)
      ctx.lineTo(x,y-3)
      ctx.fill()
    }
  }
  if (motif==='birds' || motif==='willow' || motif==='buds') {
    for(let i=0;i<5;i++) {
      const x=w*(rail ? .61:.52)+i*13
      const y=water*.53+Math.abs(2-i)*6+random()*7,r=2+random()*4
      begin(x-r,y-2)
      ctx.quadraticCurveTo(x-1,y-2,x,y+1)
      ctx.quadraticCurveTo(x+1,y-2,x+r,y-3)
      stroke(ink,1.1,.78)
    }
  }
  if (['reeds','grain','frost','buds','willow'].includes(motif)) {
    const n=motif==='buds'?9:35
    for(let i=0;i<n;i++) {
      const x=w*(rail ? .04:.91)+random()*w*.10
      const y=h-(random()*.6+.3)*(h-water+30)
      const tip=x-(6+random()*22)
      begin(x,h)
      ctx.quadraticCurveTo(x,h-37,tip,y)
      stroke(ink,.55+random()*.5,.32+random()*.34)
      if(motif==='grain' || motif==='willow') {
        begin(tip,y)
        ctx.quadraticCurveTo(tip-4,y-6,tip-13,y-8)
        stroke(motif==='grain'?ochre:ink,1+random()*2,.65)
      } else if(motif==='buds')dot(tip,y,2.2,ochre,.8)
      else if(motif==='frost')dot(tip,y,1.7,light,.97)
    }
  }
  if (motif==='snow' || motif==='rain') {
    for(let i=0;i<w*.36;i++) {
      const x=random()*w,y=random()*water
      if (motif==='snow') dot(x,y,.3+random()*1.4,light,.26+random()*.5)
      else {
        begin(x,y)
        ctx.lineTo(x-3,y+5+random()*12)
        stroke(ink,.5,.10+random()*.16)
      }
    }
  }
  // Lose both paper edges softly, so the pair can be cropped independently.
  const fade=ctx.createLinearGradient(0,0,0,h)
  for(const [at,color] of [[0,'#0000'],[.29,'#000'],[.77,'#000'],[1,'#0000']])
    fade.addColorStop(at,color)
  ctx.globalCompositeOperation='destination-in'
  ctx.globalAlpha=1
  ctx.fillStyle=fade
  ctx.fillRect(0,0,w,h)
  ctx.globalCompositeOperation='source-over'
}
