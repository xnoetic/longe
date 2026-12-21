/-
  LongeFormal — Lean 4 formal models of Longe's core business semantics.

  Modules:
  - `LongeFormal.Cordis.*`    : Cordis framework semantics (events, scopes, services, registry)
  - `LongeFormal.Session.*`   : session persistence 
  - `LongeFormal.Authz.*`     : authorization models 
  - `LongeFormal.Packages.*`  : plugin-package models 

  Convention: each module header records the modeled C# file, line anchors,
  modeling assumptions, and what was abstracted away.

  Longe 复用批次：只导入随迁入代码一起迁入的旧模型（见 runtime/reuse/README.md）。
-/
import LongeFormal.DurableTasks.Idempotency
import LongeFormal.DurableTasks.LeaseSignal
import LongeFormal.DurableTasks.ScanCoalescing
import LongeFormal.DurableTasks.SettledCache
import LongeFormal.DurableTasks.StateMachine
import LongeFormal.DurableTasks.TimedWait
import LongeFormal.DurableTasks.UnloadOrder
import LongeFormal.Evolution.EgressRedirect
import LongeFormal.Jobs.SubprocessFence
import LongeFormal.LocalStorage.AtomicPublish
import LongeFormal.LocalStorage.DaclProvenance
import LongeFormal.LocalStorage.OwnerOnly
import LongeFormal.LocalStorage.PermissionPreservation
import LongeFormal.LocalStorage.SecureOpen
import LongeFormal.Meeting.Protocol
import LongeFormal.Protocols.ClaudePermissionRouting
import LongeFormal.Protocols.CodexForeignMcpDiagnostic
import LongeFormal.Skills.ExportJournal
import LongeFormal.Skills.GitSkillLocale
import LongeFormal.Novel.ArchiveSchema
import LongeFormal.Novel.Authority
import LongeFormal.Novel.Story
import LongeFormal.Novel.Context
import LongeFormal.Novel.ChapterContinuity
import LongeFormal.Novel.ProductionBasic
import LongeFormal.Novel.ProductionGate
import LongeFormal.Novel.ModelEnvelopeShape
import LongeFormal.Novel.ExportCompletion
import LongeFormal.Novel.ContinuityLedger
import LongeFormal.Novel.RevisionSafety
import LongeFormal.Novel.ReviewEvidence
import LongeFormal.Novel.ReviewIntake
import LongeFormal.Novel.ReviewQuoteLocation
import LongeFormal.Novel.ReviewStyle
import LongeFormal.Novel.RevisionInput
import LongeFormal.Novel.OutcomeResolution
import LongeFormal.Novel.ContractDocument
import LongeFormal.Novel.DirectionSeed
import LongeFormal.Novel.TrialSeedRendering
import LongeFormal.Novel.ExclusionMatching
import LongeFormal.Novel.ResumeEpoch
import LongeFormal.Novel.StateTransitionAtomicity
import LongeFormal.Novel.AgentAuthority
import LongeFormal.Novel.VariantPromotion
import LongeFormal.Novel.StyleSamples
import LongeFormal.Expedition.Blueprint
import LongeFormal.Expedition.BlueprintTemplates
import LongeFormal.Expedition.Construction
import LongeFormal.Expedition.LayoutSync
import LongeFormal.Expedition.ShowPreferences
import LongeFormal.Sandbox.Types
import LongeFormal.Sandbox.WritableRoots
import LongeFormal.Sandbox.AdditionalWritableRoots
import LongeFormal.Sandbox.LandlockConfinement
import LongeFormal.Sandbox.PolicyResolution
import LongeFormal.Sandbox.PolicyGate
import LongeFormal.Sandbox.ScopedExecution
