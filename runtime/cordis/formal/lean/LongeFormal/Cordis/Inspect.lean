/-
# Cordis 检查工具及子 Agent 应答（#1523）
- src/Longe.Extensions/CordisExtensionsPlugin.cs：Apply、InspectTool。SDK 只读装配和查询准入。
- src/Longe.Extensions/CordisInspectRegistry.cs：QueryClientAsync、ResolveClientQuery、Dispose。
- src/Longe.Web.Client/DynamicRunnerRemoteFace.cs：Handlers，检查应答按在线 Agent 路由。
假设一次工具调用的 JSON 与 provider 输入校验已折叠为合法性，fresh 请求号不会复用。
Agent 使用 exact 身份；同 id 替换实例对应不同自然数。抽象网络、随机数和计时器实现，
超时、取消和卸载均撤销等待中的唯一槽，失联后等待由有界时钟推进。
-/
namespace LongeFormal.Cordis.Inspect

inductive Command | directory | host | client | refused deriving DecidableEq

def classify (hasQuery valid client online : Bool) : Command :=
  if !hasQuery then .directory
  else if !valid then .refused
  else if !client then .host
  else if online then .client else .refused

theorem empty_lists (valid client online : Bool) :
    classify false valid client online = .directory := by rfl

theorem invalid_never_dispatches (client online : Bool) :
    classify true false client online = .refused := by rfl

theorem offline_client_fails : classify true true true false = .refused := by decide

structure Tools where
  inspect : Bool
  dynamic : Bool
  self : Bool

def mounted (inspectOnly : Bool) : Tools := ⟨true, !inspectOnly, !inspectOnly⟩

theorem sdk_read_only :
    (mounted true).inspect = true ∧ (mounted true).dynamic = false ∧
    (mounted true).self = false := by decide

structure Ticket where
  request : Nat
  agent : Nat
  deriving DecidableEq

/-- 旧路由只认可根 Agent，且仅比较公开的 id。 -/
def oldAck (root samePublicId valid : Bool) := root && samePublicId && valid

theorem old_child_times_out : oldAck false true true = false := by decide
theorem old_replacement_claims : oldAck true true true = true := by decide

def ack (pending : Option Ticket) (reply : Ticket) (valid : Bool) : Bool × Option Ticket :=
  if valid ∧ pending = some reply then (true, none) else (false, pending)

theorem live_child_can_reply (t : Ticket) :
    ack (some t) t true = (true, none) := by simp [ack]

theorem wrong_owner_or_request (a b : Ticket) (h : a.agent ≠ b.agent ∨ a.request ≠ b.request)
    (valid : Bool) : ack (some a) b valid = (false, some a) := by
  have ne : a ≠ b := by
    intro he
    subst b
    simp at h
  simp [ack, ne]

theorem failure_does_not_claim (pending : Option Ticket) (reply : Ticket) :
    ack pending reply false = (false, pending) := by simp [ack]

theorem withdrawn_not_claimable (reply : Ticket) (valid : Bool) :
    ack none reply valid = (false, none) := by simp [ack]

theorem at_most_once (pending : Option Ticket) (reply : Ticket) (valid : Bool)
    (h : (ack pending reply valid).1 = true) (other : Ticket) :
    (ack (ack pending reply valid).2 other true).1 = false := by
  unfold ack at h
  split at h
  · rename_i he
    simp [ack, he]
  · contradiction

end LongeFormal.Cordis.Inspect
