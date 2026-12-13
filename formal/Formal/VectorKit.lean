/-
向量框架：把模型算出的期望值写成 JSON 向量文件，供真实实现回放。

向量文件只有一种形状：

    {"vectors":[{"op":…,"name":…,<输入字段…>,"expected":…}, …]}

* 一个模型一份向量清单、一个文件（见 `HostVectors.lean`），清单登记在 `Vectors.lean` 的 `manifest` 里；
* 一条向量是一段已编码的 JSON 对象文本，只通过 `vec` 构造，字段值用本文件的 `*Json` 函数编码；
* 同一份源码生成的文件逐字节相同：这里不读时钟、环境变量和随机数，文件里的顺序就是清单的顺序。

实现侧没有对应物——这是生成器基建，不是模型。
-/
namespace Formal

/-- 一位十六进制数字（大写）。 -/
def dig (m : Nat) : Char := if m < 10 then Char.ofNat (48 + m) else Char.ofNat (55 + m)

/-- Minimal JSON string escaping: `"`, `\`, the shorthand control chars
(`\r`, `\n`, `\t`, `\b`, `\f`), and the rest of the C0 range as `\u00XX`
(a raw control character makes JSON parsers reject the file). -/
def jsonEscape (s : String) : String :=
  String.mk (s.toList.flatMap (fun c => (match c with
    | '"' => "\\\"" | '\\' => "\\\\" | '\n' => "\\n" | '\r' => "\\r"
    | '\t' => "\\t" | '\u0008' => "\\b" | '\u000C' => "\\f"
    | c => if c.toNat < 0x20 then
        String.mk ['\\', 'u', '0', '0', dig (c.toNat / 16), dig (c.toNat % 16)]
      else String.singleton c).toList))

def strJson (s : String) : String := s!"\"{jsonEscape s}\""

def boolJson : Bool → String | true => "true" | false => "false"

def natJson (n : Nat) : String := toString n

def intJson (n : Int) : String := toString n

/-- `none` 写成 `null`，`some a` 用 `enc` 编码。 -/
def optJson {α : Type} (enc : α → String) : Option α → String
  | some a => enc a | none => "null"

/-- JSON 数组，元素用 `enc` 编码。 -/
def listJson {α : Type} (enc : α → String) (xs : List α) : String :=
  "[" ++ String.intercalate "," (xs.map enc) ++ "]"

/-- 一条向量：`{"op":…,"name":…,<fields…>,"expected":…}`。
`fields` 是 `(字段名, 已编码的 JSON 值)`，`expected` 也是已编码的 JSON 值。 -/
def vec (op name : String) (fields : List (String × String)) (expected : String) : String :=
  let pairs := [("op", strJson op), ("name", strJson name)] ++ fields ++ [("expected", expected)]
  "{" ++ String.intercalate "," (pairs.map fun (key, value) => strJson key ++ ":" ++ value) ++ "}"

/-- 一条向量的操作名（`vec` 把 `op` 写在最前面）。 -/
def vectorOp (v : String) : Option String :=
  match v.splitOn "\"op\":\"" with
  | _ :: after :: _ => (after.splitOn "\"").head?
  | _ => none

def dedupStrings (xs : List String) : List String :=
  xs.foldl (fun acc x => if acc.contains x then acc else acc ++ [x]) []

/-- 一份清单里出现过的操作名，按首次出现的顺序。从向量推导，不另外手写。 -/
def derivedOps (vs : List String) : List String :=
  dedupStrings (vs.filterMap vectorOp)

/-- 向量文件的全文。 -/
def vectorDoc (vs : List String) : String :=
  "{\"vectors\":[" ++ String.intercalate ",\n" vs ++ "]}\n"

/-- 一个模型的向量文件：文件名（不带目录）和它的向量清单。 -/
structure VectorFile where
  fileName : String
  vectors : List String

/-- 把清单里的每个文件写到 `dir` 下，并各打印一行摘要。文件名重复时报错，不让后一个盖掉前一个。 -/
def writeVectorFiles (dir : System.FilePath) (files : List VectorFile) : IO Unit := do
  let names := files.map (·.fileName)
  if (dedupStrings names).length != names.length then
    throw <| IO.userError s!"vector manifest lists a file name twice: {names}"
  IO.FS.createDirAll dir
  for file in files do
    IO.FS.writeFile (dir / file.fileName) (vectorDoc file.vectors)
    IO.println
      s!"{file.fileName}: {file.vectors.length} vectors, ops: {String.intercalate ", " (derivedOps file.vectors)}"

end Formal
