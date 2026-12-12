/-
Exhaustive-domain certificates for vector generation.

Most vector ops replay a hand-picked grid; for an op whose input domain is finite
and small, the replay can instead cover the *whole* domain, so the replay on the
implementation is a complete check on that domain rather than a sample. This
file turns ad-hoc "full truth table" comments into a mechanism:

  * `FiniteDomain α` packages an enumeration `all` with a *proof* `complete`
    that every value of `α` occurs in it; instances compose over `Bool`,
    `Option`, and products, and closed enums get a `cases`-proved instance;
  * `exhaustiveVectors mk` is the only way a certified op builds its vectors:
    one vector per domain element, in enumeration order (byte-identical to the
    nested `flatMap`/`map` grids it replaces);
  * `exhaustiveVectors_mem_iff` — the generated set is exactly the image of the
    full domain (every input's vector is present, nothing else is);
  * `exhaustiveVectors_length` — exactly one vector per domain element.

In a model's vector list (`<Model>Vectors.lean`) a certified op is (a) defined
through `exhaustiveVectors`, and (b) pinned next to it by a compile-time
`example` instantiating `exhaustiveVectors_length` or `exhaustiveVectors_complete`
at that op, so a hand-written extra vector, a dropped one, or a generator no
longer routed through the domain stops the build:

    def gateVectors : List String :=
      exhaustiveVectors (α := Bool × Bool) fun (locked, owner) =>
        vec "gate" s!"{locked}-{owner}" [("locked", boolJson locked), ("owner", boolJson owner)]
          (boolJson (gate locked owner))

    example : gateVectors.length = exhaustiveCard (Bool × Bool) := exhaustiveVectors_length _

Implementation mapping: none — this is generator infrastructure. What it certifies
is the *coverage* of the committed vectors over the modeled input domain; that the
model's domain matches the implementation's input domain (e.g. the enum member list)
remains the per-model direction premise.
-/
namespace Formal

/-- A finite input domain whose enumeration is proven complete. -/
class FiniteDomain (α : Type) where
  all : List α
  complete : ∀ a : α, a ∈ all

instance : FiniteDomain Bool where
  all := [false, true]
  complete := by intro b; cases b <;> simp

instance {α : Type} [FiniteDomain α] : FiniteDomain (Option α) where
  all := none :: (FiniteDomain.all (α := α)).map some
  complete := by
    intro o
    cases o with
    | none => exact List.mem_cons_self
    | some a => exact List.mem_cons_of_mem _ (List.mem_map.mpr ⟨a, FiniteDomain.complete a, rfl⟩)

instance {α β : Type} [FiniteDomain α] [FiniteDomain β] : FiniteDomain (α × β) where
  all := (FiniteDomain.all (α := α)).flatMap fun a => (FiniteDomain.all (α := β)).map fun b => (a, b)
  complete := by
    intro p
    obtain ⟨a, b⟩ := p
    exact List.mem_flatMap.mpr
      ⟨a, FiniteDomain.complete a, List.mem_map.mpr ⟨b, FiniteDomain.complete b, rfl⟩⟩

/-- Number of elements in a certified domain (the expected vector count). -/
def exhaustiveCard (α : Type) [FiniteDomain α] : Nat := (FiniteDomain.all (α := α)).length

/-- The vectors of an exhaustively covered op: one per domain element. -/
def exhaustiveVectors {α : Type} [FiniteDomain α] (mk : α → String) : List String :=
  (FiniteDomain.all (α := α)).map mk

/-- Completeness: every input of the domain has its vector in the generated set. -/
theorem exhaustiveVectors_complete {α : Type} [FiniteDomain α] (mk : α → String) (a : α) :
    mk a ∈ exhaustiveVectors mk :=
  List.mem_map.mpr ⟨a, FiniteDomain.complete a, rfl⟩

/-- The generated set is exactly the image of the full domain. -/
theorem exhaustiveVectors_mem_iff {α : Type} [FiniteDomain α] (mk : α → String) (s : String) :
    s ∈ exhaustiveVectors mk ↔ ∃ a : α, mk a = s := by
  constructor
  · intro h
    obtain ⟨a, _, rfl⟩ := List.mem_map.mp h
    exact ⟨a, rfl⟩
  · rintro ⟨a, rfl⟩
    exact exhaustiveVectors_complete mk a

/-- Exactly one vector per domain element. -/
theorem exhaustiveVectors_length {α : Type} [FiniteDomain α] (mk : α → String) :
    (exhaustiveVectors mk).length = exhaustiveCard α := by
  simp [exhaustiveVectors, exhaustiveCard]

/-- Product domains multiply: the certificate count of a grid is the product of its axes. -/
theorem exhaustiveCard_prod (α β : Type) [FiniteDomain α] [FiniteDomain β] :
    exhaustiveCard (α × β) = exhaustiveCard α * exhaustiveCard β := by
  simp only [exhaustiveCard, FiniteDomain.all]
  induction (FiniteDomain.all (α := α)) with
  | nil => simp
  | cons a rest ih => simp [List.flatMap_cons, ih, Nat.succ_mul, Nat.add_comm]

theorem exhaustiveCard_bool : exhaustiveCard Bool = 2 := rfl

theorem exhaustiveCard_option (α : Type) [FiniteDomain α] :
    exhaustiveCard (Option α) = exhaustiveCard α + 1 := by
  simp [exhaustiveCard, FiniteDomain.all]

end Formal
