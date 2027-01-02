// R-46, D-123. The two desk styles. Content and operations are the same in both.
// 案头自己没有底子，节气山水一直画到窗底。这里只画选样式时的那幅小样。
export const DESK_STYLES = [
  { id:'shore', name:'临水', note:'名字立在水线上' },
  { id:'glaze', name:'釉色', note:'一款应用一件小釉器' }
]
const GLAZES = [['#9fc3c2','#3d6464'],['#dccfae','#6d6040'],['#b4c8d9','#41596f'],['#c3aebd','#604b5b']]
const ridge = (x,phase) => .5 + .27*Math.sin(x*2.1+phase) + .15*Math.sin(x*4.7+phase*1.7) + .08*Math.sin(x*9.3+phase*2.9)

const painters = {
  shore(c,w,h,dark) {
    const y = Math.round(h*.56)
    c.fillStyle = dark ? 'rgb(160 185 200 / .5)' : 'rgb(67 90 108 / .5)'
    c.fillRect(10,y,w-20,1)
    for (let i=0; i<3; i++) {
      const x = 14+i*(w-24)/3
      c.fillStyle = dark ? '#e2e9ed' : '#1f2a30'
      c.fillRect(x,y-9,22,4)
      c.fillStyle = dark ? 'rgb(163 177 186 / .6)' : 'rgb(74 87 94 / .5)'
      c.fillRect(x,y+8,28,2)
      c.fillRect(x,y+14,18,2)
    }
  },
  glaze(c,w,h,dark) {
    GLAZES.forEach(([day,night],i) => {
      c.fillStyle = dark ? night : day
      c.beginPath()
      c.roundRect(14+i*(w-22)/4,h-34,22,22,6)
      c.fill()
    })
  }
}

/** 选样式时的小样：同一片远山，上面摆法不同。 */
export function paintSample(canvas,{ style,dark,width,height }) {
  const ratio = Math.min(2,window.devicePixelRatio || 1)
  canvas.width = Math.round(width*ratio)
  canvas.height = Math.round(height*ratio)
  const c = canvas.getContext('2d')
  if (!c) return
  c.setTransform(ratio,0,0,ratio,0,0)
  c.fillStyle = dark ? '#10181e' : '#f8f6f1'
  c.fillRect(0,0,width,height)
  for (const [phase,high,alpha] of [[2.2,.8,.12],[4.4,.55,.18]]) {
    c.fillStyle = `rgb(${dark ? '120 150 165' : '96 128 140'} / ${alpha})`
    c.beginPath()
    c.moveTo(0,height)
    for (let x=0; x<=width; x+=3) c.lineTo(x,height-ridge(x/width*3.2,phase)*height*high)
    c.lineTo(width,height)
    c.fill()
  }
  painters[style](c,width,height,dark)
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

// 随附应用图标（清琉双墨：精细墨线 + 淡青釉透面 + 朱砂点睛，日夜配色由 CSS 变量控制）。
const bundledApps = {
  'ai.longe.workbench': ['workbench', [
    ['path',{ class:'am-wash',d:'M5.8 5.2h6.4a6.4 6.4 0 0 0 7.2 7.2v5.4a2.8 2.8 0 0 1-2.8 2.8H5.8A2.8 2.8 0 0 1 3 17.8V8a2.8 2.8 0 0 1 2.8-2.8Z' }],
    ['path',{ class:'am-ink',d:'M12.2 5.2H5.8A2.8 2.8 0 0 0 3 8v9.8a2.8 2.8 0 0 0 2.8 2.8h10.8a2.8 2.8 0 0 0 2.8-2.8v-5.4' }],
    ['path',{ class:'am-ink',d:'M7.1 10.4l3 2.5-3 2.5M11.8 15.4h3.6' }],
    ['path',{ class:'am-red',d:'M17.8 3.2C18.2 5.6 18.8 6.2 21.2 6.6C18.8 7 18.2 7.6 17.8 10C17.4 7.6 16.8 7 14.4 6.6C16.8 6.2 17.4 5.6 17.8 3.2Z' }]
  ]],
  'ai.longe.shiye': ['shiye', [
    ['path',{ class:'am-wash am-ink',d:'M6 3h7.8l4.2 4.2V19a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z' }],
    ['path',{ class:'am-ink',d:'M13.8 3v3.2a1 1 0 0 0 1 1H18' }],
    ['path',{ class:'am-red',d:'M7.4 3h2.9v6L8.85 7.75 7.4 9V3Z' }],
    ['path',{ class:'am-ink',d:'M7.5 13.6h7.6M7.5 17h5' }]
  ]],
  'ai.longe.skills': ['skills', [
    ['path',{ class:'am-wash am-ink',d:'M10.8 3.2C11.4 8.3 12.6 9.5 17.7 10.1C12.6 10.7 11.4 11.9 10.8 17C10.2 11.9 9 10.7 3.9 10.1C9 9.5 10.2 8.3 10.8 3.2Z' }],
    ['path',{ class:'am-red',d:'M17.8 14C18.2 16.2 18.8 16.8 21 17.2C18.8 17.6 18.2 18.2 17.8 20.4C17.4 18.2 16.8 17.6 14.6 17.2C16.8 16.8 17.4 16.2 17.8 14Z' }]
  ]],
  'ai.longe.calendar': ['calendar', [
    ['path',{ class:'am-wash',d:'M3.4 7.8A2.8 2.8 0 0 1 6.2 5h11.6a2.8 2.8 0 0 1 2.8 2.8V10H3.4Z' }],
    ['rect',{ class:'am-ink',x:3.4,y:5,width:17.2,height:15.6,rx:2.8 }],
    ['path',{ class:'am-ink',d:'M3.4 10h17.2M8 2.8v3.9M16 2.8v3.9M7 14h3.6M7 17.1h2.4' }],
    ['circle',{ class:'am-red',cx:15.9,cy:15.5,r:2.4 }]
  ]],
  'ai.longe.whiteboard': ['whiteboard', [
    ['rect',{ class:'am-wash am-ink',x:2.8,y:3.6,width:8.7,height:6.8,rx:1.9 }],
    ['rect',{ class:'am-wash am-ink',x:12.5,y:13.6,width:8.7,height:6.8,rx:1.9 }],
    ['path',{ class:'am-ink',d:'M11.5 7c3.7 0 5.3 2 5.3 6.6M9.1 17h3.4' }],
    ['circle',{ class:'am-red',cx:6.6,cy:17,r:2.3 }]
  ]],
  'ai.longe.ledger': ['ledger', [
    ['path',{ class:'am-wash',d:'M4.4 5.6A2.4 2.4 0 0 1 6.8 3.2h1.6v17.6H6.8a2.4 2.4 0 0 1-2.4-2.4Z' }],
    ['rect',{ class:'am-ink',x:4.4,y:3.2,width:15.2,height:17.6,rx:2.4 }],
    ['path',{ class:'am-ink',d:'M8.4 3.2v17.6M11 8.6h5.8M11 12.2h4.2' }],
    ['circle',{ class:'am-red',cx:15.5,cy:16.3,r:2.2 }]
  ]],
  'ai.longe.github': ['github', [
    ['rect',{ class:'am-wash am-ink',x:3.2,y:3.2,width:17.6,height:17.6,rx:3.6 }],
    ['path',{ class:'am-ink',d:'M8.4 7.4v9.2M15.6 10.6v2.2a3.2 3.2 0 0 1-3.2 3.2H8.4' }],
    ['circle',{ class:'am-ink',cx:8.4,cy:7.4,r:1.7 }],
    ['circle',{ class:'am-ink',cx:8.4,cy:16.6,r:1.7 }],
    ['circle',{ class:'am-red',cx:15.6,cy:8.6,r:2.1 }]
  ]]
}

export function appMark(packageId) {
  const spec = bundledApps[packageId]
  if (!spec) return null
  const [kind,parts] = spec
  const svg = document.createElementNS(ns,'svg')
  svg.setAttribute('aria-hidden','true')
  svg.setAttribute('viewBox','0 0 24 24')
  svg.classList.add('drawing','appMark')
  svg.dataset.app = kind
  for (const [tag,attrs] of parts) shape(svg,tag,attrs)
  return svg
}
