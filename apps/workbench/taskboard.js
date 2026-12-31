// Host R-99 · Collaboration CR-24..CR-29 · D-122 · #380.
// TaskBoard has been promoted to Longe Host's trusted surface.
// The sandboxed Workbench page keeps only the read-only header badge (summary) and asks Host shell to open the board.

let tbSummary = null

function syncTaskBoardHeader(){
  const btn=$('openTaskBoard')
  const badge=$('tbHeaderBadge')
  if(!btn)return
  btn.hidden=!!state?.tutorial
  if(!badge)return
  const attention=Number(tbSummary?.attentionCount||0)+Number(tbSummary?.overdueCount||0)
  badge.textContent=String(attention)
  badge.hidden=attention<=0||!!state?.tutorial
}

async function tbRefresh(quiet=false){
  try{
    const next=await call('taskBoard',{action:'summary'})
    if(aborted)return
    tbSummary=next
    syncTaskBoardHeader()
  }catch{
    if(!quiet)syncTaskBoardHeader()
  }
}

async function openTaskBoardDialog(){
  try{
    await Longe.present('taskBoard',session||'',undefined,undefined,$('openTaskBoard')?.getBoundingClientRect().toJSON())
    await tbRefresh(true)
  }catch{}
}

function bindTaskBoard(){
  const openBtn=$('openTaskBoard')
  if(openBtn)openBtn.onclick=guard(openTaskBoardDialog)
  tbRefresh(true)
}
