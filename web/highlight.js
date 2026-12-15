// R-24. A small scanner for the read-only preview: comments, strings, numbers and keywords.
// It returns plain [kind, text] pairs and never markup, so file contents stay in text nodes.
const words=text=>new Set(text.split(' '))
const cLike=words('abstract as assert async await base bool boolean break byte case catch char class const continue decimal default defer delegate delete do double dynamic else enum event explicit export extends extern false final finally fixed float fn for foreach from func function get go goto if impl implements implicit import in init inout instanceof int interface internal is let lock long loop map match mod module move mut namespace nameof native new nil null object of operator out override package params private protected protocol public readonly record ref register required return sbyte sealed select self set short sizeof static string struct super switch synchronized template this throw throws trait transient true try type typedef typename typeof uint ulong undefined union unsafe unsigned use using val var virtual void volatile when where while with yield')
const hashLike=words('and as assert async await begin break case class continue def del do done elif else elsif end ensure esac except export false False fi finally for from function global if import in is lambda let local module nil None nonlocal not or pass raise require rescue return self set source then true True try unless until when while with yield FROM RUN COPY WORKDIR ENV ARG CMD ENTRYPOINT EXPOSE')
const sql=words('add all alter and any as asc begin between by case cascade check column commit constraint create cross database default delete desc distinct drop else end exists false for foreign from full grant group having if in index inner insert into is join key left like limit not null offset on or order outer primary references right rollback row select set table then to transaction true union unique update using values view when where with')
const lean=words('abbrev axiom by calc class def deriving do else end example example extends false for from fun have if import in inductive instance let macro match mut mutual namespace noncomputable notation open opaque partial private protected public return section show sorry structure suffices syntax then theorem true try unfold universe variable where while with at simp exact intro apply rfl cases induction rw omega decide module')
const css=words('important media supports container keyframes import layer from to and not only')
const block=/\/\*[\s\S]*?(?:\*\/|$)/,line=/\/\/[^\n]*/,hash=/(?<![^\s;(){}])#[^\n]*/,dash=/--[^\n]*/
const double=/"(?:\\[\s\S]|[^"\\\n])*"?/,single=/'(?:\\[\s\S]|[^'\\\n])*'?/,back=/`(?:\\[\s\S]|[^`\\])*`?/
const triple=/"""[\s\S]*?(?:"""|$)|'''[\s\S]*?(?:'''|$)/
const families={
  c:{comment:[block,line],text:[/"""[\s\S]*?(?:"""|$)/,/@"(?:""|[^"])*"?/,double,single,back],words:cLike},
  hash:{comment:[hash],text:[triple,double,single],words:hashLike},
  data:{comment:[hash],text:[double,single],words:words('true false null yes no on off'),key:/^[ \t-]*[\w.\-/]+(?=\s*[:=])/m},
  json:{comment:[block,line],key:/"(?:\\.|[^"\\\n])*"(?=\s*:)/,text:[double],words:words('true false null')},
  sql:{comment:[block,dash],text:[single,double],words:sql,fold:true},
  lean:{comment:[/\/-[\s\S]*?(?:-\/|$)/,dash],text:[double],words:lean},
  css:{comment:[block],text:[double,single],key:/(?:--)?[a-z-]+(?=\s*:)/,words:css},
  markup:{comment:[/<!--[\s\S]*?(?:-->|$)/],key:/<\/?[A-Za-z][\w:.-]*|\/?>/,text:[double],words:new Set()}
}
const byExtension={
  c:'c h cc cpp cxx hpp hh cs java kt kts scala swift go rs js mjs cjs jsx ts mts cts tsx php dart groovy gradle proto m mm zig sol glsl vue svelte',
  hash:'py pyi rb sh bash zsh fish pl r jl ex exs mk cmake nix tcl ps1 dockerfile makefile justfile gemfile rakefile',
  data:'yaml yml toml ini cfg conf env properties editorconfig gitignore gitattributes lock',
  json:'json jsonc json5 webmanifest map',sql:'sql',lean:'lean',css:'css scss sass less',
  markup:'html htm xml svg xhtml csproj props targets plist resx xaml slnx config'
}
const language=new Map(Object.entries(byExtension).flatMap(([family,list])=>list.split(' ').map(x=>[x,family])))
const aliases={javascript:'js',typescript:'ts',csharp:'cs','c#':'cs','c++':'cpp',golang:'go',rust:'rs',python:'py',ruby:'rb',shell:'sh',console:'sh',kotlin:'kt'}
const ready=new Map()
const numeral='\\b(?:0[xXbBoO][\\da-fA-F_]+|\\d[\\d_]*(?:\\.\\d+)?(?:[eE][+-]?\\d+)?)[a-zA-Z%]*\\b'

export function languageOf(name){
  const file=name.split('/').at(-1).toLowerCase()
  const word=file.includes('.')?file.split('.').at(-1):file
  return language.get(aliases[word]||word)||null
}
export function tokens(text,name){
  const family=languageOf(name)
  if(!family)return [[null,text]]
  const rule=families[family]
  if(!ready.has(family)){
    const group=list=>'('+list.map(r=>'(?:'+r.source+')').join('|')+')'
    ready.set(family,new RegExp([group(rule.comment),group(rule.key?[rule.key]:[/(?!)/]),group(rule.text),
      '('+numeral+')','([\\p{L}_$][\\p{L}\\p{N}_$]*)'].join('|'),'gmu'))
  }
  const pattern=ready.get(family),result=[]
  let at=0
  const push=(kind,part)=>{
    if(!part)return
    const last=result.at(-1)
    if(last&&last[0]===kind)last[1]+=part
    else result.push([kind,part])
  }
  pattern.lastIndex=0
  for(const m of text.matchAll(pattern)){
    push(null,text.slice(at,m.index))
    const word=m[5]
    push(m[1]!=null?'comment':m[2]!=null?'name':m[3]!=null?'text':m[4]!=null?'number':
      rule.words.has(rule.fold?word.toLowerCase():word)?'word':null,m[0])
    at=m.index+m[0].length
  }
  push(null,text.slice(at))
  return result
}
