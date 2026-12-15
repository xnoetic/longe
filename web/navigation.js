// A-34/A-35, D-29. Move the underline between live controls. Only the incoming
// surface animates. No snapshots of documents and no second interactive frame.
export function createTransitions(root) {
  const bar=root.querySelector('#workbar')
  const reduced=matchMedia('(prefers-reduced-motion: reduce)')
  const line=document.createElement('i')
  line.className='locationLine'
  line.setAttribute('aria-hidden','true')
  const curve='cubic-bezier(.2,.75,.25,1)'
  let main,companion,glide,animations=[]
  function land() {
    glide?.remove()
    glide=undefined
    line.hidden=false
  }
  function finish() {
    for (const animation of animations) animation.cancel()
    animations=[]
    land()
  }
  reduced.addEventListener('change',finish)
  function enter(surface,direction) {
    const from=reduced.matches ? {opacity:.82} :
      {opacity:.56,transform:'translateX('+direction*8+'px)'}
    animations.push(surface.animate([from,{opacity:1,transform:'none'}],
      {duration:reduced.matches?85:165,easing:curve}))
  }
  return {
    clear() { finish();main=companion=undefined;line.remove() },
    anchor:()=>(glide || line).getBoundingClientRect(),
    show(next,side,origin) {
      const target=bar.querySelector('#opened .selected, #barBrand[aria-current]')
      if (target) target.append(line)
      else line.remove()
      if (next===main && side===companion) return
      finish()
      if (main && !document.hidden && !root.classList.contains('resizing')) {
        const destination=line.getBoundingClientRect()
        const travel=origin.width && destination.width ? origin.left-destination.left : 0
        if (next!==main) {
          // A page moving back towards the brand enters from the left.
          enter(next,travel>0 || (!travel && next.id==='library') ? -1:1)
          if (travel && !reduced.matches) {
            // A temporary rule belongs to the whole toolbar, outside the
            // clipped tab strip. On reversal, start at its current position.
            glide=line.cloneNode()
            glide.style.left=(destination.left-bar.getBoundingClientRect().left)+'px'
            glide.style.width=destination.width+'px'
            bar.append(glide)
            line.hidden=true
            const movement=glide.animate([
              {transform:'translateX('+travel+'px) scaleX('+origin.width/destination.width+')'},
              {transform:'none'}
            ],{duration:190,easing:curve})
            movement.onfinish=()=>{ if (movement.effect.target===glide) land() }
            animations.push(movement)
          }
        }
        if (side && side!==companion) enter(side,root.dataset.side==='left'?-1:1)
      }
      main=next
      companion=side
    }
  }
}
