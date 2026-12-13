import Lake
open Lake DSL

-- Pinned, dependency-free Lake package: no `require`, so `lake build` never fetches anything.
-- Verification command: `lake build` (toolchain pinned by lean-toolchain); full gate: `gate/formal-gate.sh`.
package «formal» where

-- `andSubmodules` builds every file under `Formal/`, imported or not, so a model
-- that nobody imports yet still has to compile.
@[default_target]
lean_lib «Formal» where
  srcDir := "."
  globs := #[.andSubmodules `Formal]

@[default_target]
lean_exe vectors where
  root := `Vectors
