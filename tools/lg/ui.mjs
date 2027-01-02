// R-68 / S-100..102. Synthetic draw_ui arguments, never installed or submitted.
import {mkdtempSync,writeFileSync} from 'node:fs'
import {join} from 'node:path'
import {tmpdir} from 'node:os'

export function uiSeed(){
  const directory=mkdtempSync(join(tmpdir(),'longe-ui-'))
  const catalogId='https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json'
  const path=x=>({'@path':x})
  function sample(surfaceId,text,dataModel,components){
    const ui={version:'1.0',createSurface:{catalogId,surfaceId,dataModel,components}}
    const file=join(directory,surfaceId+'.json')
    writeFileSync(file,JSON.stringify({text,ui},null,2)+'\n',{flag:'wx',mode:0o600})
    return file
  }
  const loan=sample('loan','等额本息试算。调整金额可查看每月还款。',{amount:80,rate:3.4,years:30},[
    {id:'root',component:'Column',children:['monthly','amount']},
    {id:'monthly',component:'Stat',main:true,label:'每月还款',unit:'元',
      value:{'@call':'calc',args:{expr:'fix(amount*10000*rate/1200*(1+rate/1200)^(12*years)/((1+rate/1200)^(12*years)-1),2)'}}},
    {id:'amount',component:'Slider',label:'贷款金额',unit:'万元',min:20,max:300,step:5,value:path('/amount')}
  ])
  const choices=sample('choices','选择后可以先修改草稿。',{choice:'B'},[
    {id:'root',component:'Column',children:['option','draft']},
    {id:'option',component:'Choice',label:'请选择套餐',value:path('/choice'),
      options:['A','B','C'].map(value=>({value,label:'套餐 '+value}))},
    {id:'draft',component:'Button',label:'填到输入框',variant:'primary',action:{event:{name:'choose',
      userMessage:{'@call':'formatString',args:{value:'我选套餐 $'+'{choice}'}}}}}
  ])
  const invalid=sample('invalid','周一上午还剩两个名额。',{},[{id:'root',component:'Column',children:['missing']}])
  // D-138 / S-113. Read-only summary chart (no editable controls) never prompts to pack as an app.
  const readonly=sample('readonly','上月花销统计。',{total:4280,rows:[{cat:'餐饮',cost:1800},{cat:'交通',cost:680}]},[
    {id:'root',component:'Column',children:['total','bars']},
    {id:'total',component:'Stat',label:'上月支出',value:path('/total'),unit:'元'},
    {id:'bars',component:'BarChart',rows:path('/rows'),labelField:'cat',valueField:'cost'}
  ])
  // D-137 / S-109, S-111. Two independent states for the same source. The owner still chooses a board.
  const copies={title:'月供试算',kept:{amount:85,rate:3.4,years:30},board:{amount:90,rate:3.4,years:30}}
  return {directory,loan,choices,invalid,readonly,copies,submitted:false}
}
