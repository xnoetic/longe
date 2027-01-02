import Formal.LocalPackage
import Formal.DependenciesVectors

/-! R-22。取大、等、小三个方向，分别配相同和不同摘要。 -/
namespace Formal.LocalPackage

open Formal.Admission Formal.Dependencies

def stepName : VersionStep → String
  | .upgrade => "upgrade"
  | .replace => "replace"
  | .conflict => "VERSION_CONFLICT"

def versionPairs : List (Ver × Ver) :=
  [(ver 1 0 0, ver 1 0 1), (ver 1 0 0, ver 1 0 0), (ver 1 2 0, ver 1 1 9), (ver 1 0 0, ver 2 0 0),
   (ver 1 9 9, ver 1 10 0)]

def versionVectors : List String :=
  versionPairs.flatMap fun (cur, cand) =>
    [false, true].map fun same =>
      vec "version" s!"{cur.render}-{cand.render}-{if same then "same" else "other"}"
        [("current", strJson cur.render), ("candidate", strJson cand.render), ("sameDigest", boolJson same)]
        (strJson (stepName (versionGate cur cand same)))

def vectorFile : VectorFile :=
  { fileName := "local-package-vectors.json", vectors := versionVectors }

end Formal.LocalPackage
