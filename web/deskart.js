// R-46. The ground of the five desk styles. Content and operations are the same in all of them.
// 每种样式只在尺寸、日夜或样式变化时画一次，不逐帧重画。
export const DESK_STYLES = [
  { id:'lacquer', name:'漆案', note:'黑漆嵌螺钿' },
  { id:'water', name:'水面', note:'没有案板，最轻' },
  { id:'scroll', name:'笺纸', note:'素笺墨线，夜里是磁青纸' },
  { id:'stone', name:'青石', note:'字刻在石上' },
  { id:'bamboo', name:'竹简', note:'一款应用一根简' }
]

function seeded(seed) {
  return () => {
    seed = (Math.imul(seed,1664525) + 1013904223) >>> 0
    return seed / 4294967296
  }
}
const ridge = (x,phase) => .5 + .27*Math.sin(x*2.1+phase) + .15*Math.sin(x*4.7+phase*1.7) + .08*Math.sin(x*9.3+phase*2.9)

const painters = {
  // 螺钿只嵌一道边和远处一脉山，亮点随贝片的偏色走，不发光。
  lacquer(c,w,h,line,dark,random) {
    const ground = c.createLinearGradient(0,0,0,h)
    ground.addColorStop(0,dark ? '#15191c' : '#212528')
    ground.addColorStop(.3,dark ? '#101417' : '#191c1f')
    ground.addColorStop(1,dark ? '#0b0e11' : '#131618')
    c.fillStyle = ground
    c.fillRect(0,0,w,h)
    const shell = (x,y,r,a) => {
      c.fillStyle = `hsl(${168+random()*36} ${20+random()*22}% ${68+random()*16}% / ${a})`
      c.beginPath()
      c.arc(x,y,r,0,7)
      c.fill()
    }
    for (let x=9; x<w; x+=11) shell(x,line-1.5,.85,.34+random()*.26)
    const base = h-10, left = w*.42, span = w-left
    for (const [phase,high,alpha] of [[1.3,.62,.3],[3.1,.42,.5]]) {
      for (let x=left; x<w; x+=5.5) {
        const at = (x-left)/span, rise = ridge(at*3,phase)*Math.min(1,at*2.4)*(h-line)*high
        shell(x,base-rise,.8,alpha*Math.min(1,at*3))
        for (let y=base-rise+6; y<base; y+=6+random()*5)
          if (random()<.22) shell(x+random()*3,y,.6,alpha*.42*Math.min(1,at*3))
      }
    }
  },
  // 没有案板。越近的水纹越密，应用就浮在上面。
  water(c,w,h,line,dark,random) {
    const ground = c.createLinearGradient(0,0,0,h)
    ground.addColorStop(0,dark ? '#0d1418' : '#f4f6f3')
    ground.addColorStop(1,dark ? '#0f1c21' : '#e2ebe9')
    c.fillStyle = ground
    c.fillRect(0,0,w,h)
    const tone = dark ? '136 190 182' : '38 98 94'
    for (let row=0, y=line; y<h; row++, y+=7+row*1.15) {
      const near = (y-line)/Math.max(1,h-line), phase = random()*7
      for (let x=random()*12; x<w; x+=9+random()*9) {
        const swell = Math.sin(x*.012+phase)*Math.sin(x*.0043+phase*2)
        if (row && swell<-.12) continue
        c.fillStyle = `rgb(${tone} / ${row ? (.1+near*.2)*(.5+swell*.6) : .34})`
        c.fillRect(x,y+swell*2.4,2.2+near*4.4,row ? .9 : 1)
      }
    }
  },
  // 一张素笺，墨线分栏，右下角一抹远山。夜里换成磁青纸，描泥金线。
  scroll(c,w,h,line,dark,random) {
    const ground = c.createLinearGradient(0,0,0,h)
    ground.addColorStop(0,dark ? '#172233' : '#fcfaf3')
    ground.addColorStop(1,dark ? '#111a28' : '#f6f1e3')
    c.fillStyle = ground
    c.fillRect(0,0,w,h)
    c.fillStyle = dark ? 'rgb(190 205 230 / .03)' : 'rgb(120 100 60 / .05)'
    for (let i=0; i<w*h/3200; i++) c.fillRect(random()*w,random()*h,3+random()*11,.6)
    const left = w*.5, span = w-left
    for (const [phase,high,alpha] of [[2.2,.6,.05],[4.4,.42,.075],[.7,.26,.1]]) {
      const wash = c.createLinearGradient(0,h-(h-line)*high,0,h)
      wash.addColorStop(0,`rgb(${dark ? '196 178 128' : '52 64 66'} / ${alpha})`)
      wash.addColorStop(1,`rgb(${dark ? '196 178 128' : '52 64 66'} / 0)`)
      c.fillStyle = wash
      c.beginPath()
      c.moveTo(left,h)
      for (let x=left; x<=w; x+=4) {
        const at = (x-left)/span
        c.lineTo(x,h-ridge(at*3.2,phase)*Math.min(1,at*1.8)*(h-line)*high)
      }
      c.lineTo(w,h)
      c.fill()
    }
    c.fillStyle = dark ? 'rgb(206 186 130 / .3)' : 'rgb(70 62 46 / .2)'
    c.fillRect(0,0,w,1)
    c.fillRect(14,line-3,w-28,1)
    c.fillStyle = dark ? 'rgb(206 186 130 / .16)' : 'rgb(70 62 46 / .12)'
    c.fillRect(14,line-.5,w-28,.6)
  },
  // 石面只有细砂和很浅的刻痕。
  stone(c,w,h,line,dark,random) {
    const ground = c.createLinearGradient(0,0,w*.3,h)
    ground.addColorStop(0,dark ? '#2b3134' : '#d6dbd9')
    ground.addColorStop(1,dark ? '#22282b' : '#c8cfcd')
    c.fillStyle = ground
    c.fillRect(0,0,w,h)
    for (let i=0; i<w*h/70; i++) {
      c.fillStyle = random()<.5 ? `rgb(20 34 36 / ${random()*(dark ? .3 : .11)})` : `rgb(255 255 255 / ${random()*(dark ? .055 : .3)})`
      const r = .5+random()*.8
      c.fillRect(random()*w,random()*h,r,r)
    }
    c.strokeStyle = dark ? 'rgb(190 205 205 / .06)' : 'rgb(70 92 92 / .1)'
    c.lineWidth = 1
    for (let i=0; i<3; i++) {
      let x = random()*w, y = line
      c.beginPath()
      c.moveTo(x,y)
      while (y<h) c.lineTo(x += (random()-.46)*34,y += 10+random()*16)
      c.stroke()
    }
    c.fillStyle = dark ? 'rgb(255 255 255 / .07)' : 'rgb(255 255 255 / .62)'
    c.fillRect(0,0,w,1)
    c.fillStyle = dark ? 'rgb(0 0 0 / .4)' : 'rgb(58 78 78 / .25)'
    c.fillRect(0,line-1,w,1)
    c.fillStyle = dark ? 'rgb(255 255 255 / .06)' : 'rgb(255 255 255 / .6)'
    c.fillRect(0,line,w,1)
  },
  // 底下是一张席子，简和编绳由样式表画，跟着应用走。
  bamboo(c,w,h,line,dark) {
    c.fillStyle = dark ? '#1b1c17' : '#ebe7da'
    c.fillRect(0,0,w,h)
    c.fillStyle = dark ? 'rgb(214 208 170 / .04)' : 'rgb(96 88 48 / .065)'
    for (let y=0; y<h; y+=5) for (let x=(Math.round(y/5)%2)*9; x<w; x+=18) c.fillRect(x,y,9,1.4)
    c.fillStyle = dark ? 'rgb(0 0 0 / .4)' : 'rgb(88 78 40 / .22)'
    c.fillRect(0,line-1,w,1)
  }
}

/** 在画布上画一种样式的底子。line 是那一条的高度。 */
export function paintDesk(canvas,{ style,dark,width,height,line }) {
  const ratio = Math.min(2,window.devicePixelRatio || 1)
  canvas.width = Math.max(1,Math.round(width*ratio))
  canvas.height = Math.max(1,Math.round(height*ratio))
  const context = canvas.getContext('2d')
  if (!context) return
  context.setTransform(ratio,0,0,ratio,0,0)
  ;(painters[style] || painters.lacquer)(context,width,height,line,dark,seeded(7331))
}

// Codex、Claude Code 和 pi 照着各自的标志画，只用来认出是谁。
const drawings = {
  codex:{ sky:['#b9a4ff','#6f7dff','#3b3ff2'], body:'M6.2 5.6a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM12.2 8a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM13.1 14.4a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM8 18.4a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM2 16a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM1.1 9.6a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM4.6 12a7.4 7.4 0 1 0 14.8 0a7.4 7.4 0 1 0 -14.8 0z', line:'M7.6 8.2l2.7 3.8-2.7 3.8M13 15.8h4.2' },
  claude:{ fill:'#d97757', body:'M12.9 11.6L8.6 1.4L7.4 .9L6.1 1.6L5.9 3L11.1 12.4zM12.9 12.2L15.3 2L14.8 .9L13.5 .8L12.6 1.7L11.1 11.8zM12.7 12.6L19.8 5.1L19.9 3.8L18.8 3L17.5 3.4L11.3 11.4zM12.2 12.9L22.4 11.1L23.2 10.3L22.9 9.1L21.7 8.7L11.8 11.1zM11.8 12.9L22 15.7L23.2 15.1L23.4 13.8L22.4 12.9L12.2 11.1zM11.4 12.7L19.3 19.9L20.4 20L21.1 19.1L20.7 17.9L12.6 11.3zM11.1 12.4L15.4 21.7L16.4 22.3L17.4 21.7L17.5 20.5L12.9 11.6zM11.1 11.9L10.1 22.2L10.8 23.3L12.1 23.2L12.9 22.2L12.9 12.1zM11.2 11.5L5.4 20L5.5 21.2L6.6 21.8L7.7 21.2L12.8 12.5zM11.5 11.2L3.1 16.4L2.6 17.5L3.3 18.4L4.6 18.3L12.5 12.8zM12 11.1L1.6 10.5L.6 11.1L.7 12.3L1.8 13L12 12.9zM12.5 11.2L4 4.9L2.8 5L2.1 6.1L2.6 7.3L11.5 12.8z' },
  pi:{ fill:'currentColor', body:'M2 2h15v10h-5v5H7v5H2zM7 7v5h5V7zM17 12h5v10h-5z' }
}
const ns = 'http://www.w3.org/2000/svg'
function shape(parent,name,values) {
  const item = document.createElementNS(ns,name)
  for (const [key,value] of Object.entries(values)) item.setAttribute(key,value)
  parent.append(item)
  return item
}
let skies = 0
export function agentMark(id) {
  const svg = document.createElementNS(ns,'svg'), drawing = drawings[id]
  svg.setAttribute('aria-hidden','true')
  svg.classList.add('drawing','agentMark')
  if (!drawing) {
    // Longe 自己是一圈点加圆心。
    svg.setAttribute('viewBox','-.5 -.5 4 4')
    for (const [cx,cy] of [[1.5,1.5],...Array.from({ length:8 },(_,i) => [1.5+1.45*Math.sin(i*Math.PI/4),1.5-1.45*Math.cos(i*Math.PI/4)])])
      shape(svg,'circle',{ cx,cy,r:.3 })
    return svg
  }
  svg.setAttribute('viewBox','0 0 24 24')
  svg.dataset.agent = id
  let fill = drawing.fill
  if (drawing.sky) {
    const sky = shape(shape(svg,'defs',{}),'linearGradient',{ id:'agentSky'+(++skies),x1:9,y1:1,x2:14,y2:23,gradientUnits:'userSpaceOnUse' })
    drawing.sky.forEach((color,i) => shape(sky,'stop',{ offset:[0,.5,1][i],'stop-color':color }))
    fill = 'url(#'+sky.id+')'
  }
  shape(svg,'path',{ d:drawing.body,fill,'fill-rule':id === 'pi' ? 'evenodd' : 'nonzero',stroke:'none' })
  if (drawing.line) shape(svg,'path',{ d:drawing.line,fill:'none',stroke:'#fff','stroke-width':1.9,'stroke-linecap':'round','stroke-linejoin':'round' })
  return svg
}
