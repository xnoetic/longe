import Formal.MaterialCard
import Formal.GeneratedUi
import Formal.SurfaceCopy
import Formal.SurfaceApp
import Formal.HostVectors
import Formal.WorkbenchVectors
import Formal.ContextMeterVectors
import Formal.HarnessVectors
import Formal.ViewsVectors
import Formal.HarnessProtocolVectors
import Formal.LiupeiVectors
import Formal.StorageVectors
import Formal.MemorySelectionVectors
import Formal.LiupeiReinsVectors
import Formal.AdmissionVectors
import Formal.DependenciesVectors
import Formal.LocalPackageVectors
import Formal.TurnCheckVectors
import Formal.ColdReviewVectors
import Formal.WorkerIsolationVectors
import Formal.WorkerConfigVectors
import Formal.WorkerTaintVectors
import Formal.MemoryDeliveryVectors
import Formal.WorkerLifecycleVectors
import Formal.WiringVectors
import Formal.AppWorkerVectors
import Formal.LocalAgentVectors
import Formal.CommandVectors
import Formal.MemoryPolicyVectors
import Formal.WorkOwnershipVectors
import Formal.CharterGateVectors
import Formal.RearviewVectors
import Formal.WebPermissionVectors
import Formal.ResourceGrantVectors
import Formal.ResourceWriteVectors
import Formal.ReferencesVectors
import Formal.SessionOrganizationVectors
import Formal.TeamHostVectors
import Formal.LeadLegionVectors
import Formal.TurnSteeringVectors
import Formal.TaskBoardVectors
import Formal.LibrarySkillVectors
import Formal.RemoteAccessVectors
import Formal.RemoteDaemonVectors
import Formal.ContextBudgetVectors
import Formal.SessionDeletionVectors
import Formal.AppNetworkVectors
import Formal.AppAccountsVectors
import Formal.ManuscriptProvenanceVectors
import Formal.WorkbenchModulesVectors
import Formal.ManuscriptTypesetVectors
import Formal.ExternalPublishVectors
import Formal.AgUiProtocolVectors
import Formal.LiupeiGateVectors
import Formal.CapabilityEconomyVectors
import Formal.GitHubAppVectors

/-!
向量生成入口：`lake exe vectors [输出目录]`，不给目录时写到 `vectors/`。
每个模型的向量文件在 `manifest` 里登记一行。
-/

def manifest : List Formal.VectorFile :=
  [ Formal.Host.vectorFile, Formal.Workbench.vectorFile, Formal.Workbench.ledgerVectorFile, Formal.Harness.vectorFile, Formal.Views.vectorFile, Formal.HarnessProtocol.vectorFile, Formal.Liupei.vectorFile,
    Formal.ContextMeter.vectorFile,
    Formal.MemorySelection.vectorFile,
    Formal.Storage.vectorFile, Formal.LiupeiReins.vectorFile, Formal.Admission.vectorFile, Formal.Dependencies.vectorFile, Formal.LocalPackage.vectorFile,
    Formal.TurnCheck.vectorFile, Formal.ColdReview.vectorFile, Formal.MemoryDelivery.vectorFile,
    Formal.WorkerIsolation.vectorFile, Formal.WorkerConfig.vectorFile, Formal.WorkerTaint.vectorFile, Formal.WorkerLifecycle.vectorFile,
    Formal.Wiring.vectorFile, Formal.AppWorker.vectorFile, Formal.LocalAgent.vectorFile, Formal.Command.vectorFile,
    Formal.MemoryPolicy.vectorFile, Formal.WorkOwnership.vectorFile, Formal.CharterGate.vectorFile,
    Formal.Rearview.vectorFile, Formal.WebPermission.vectorFile, Formal.ResourceGrant.vectorFile, Formal.ResourceWrite.vectorFile, Formal.References.vectorFile,
    Formal.SessionOrganization.vectorFile, Formal.TeamHost.vectorFile, Formal.LeadLegion.vectorFile, Formal.TurnSteering.vectorFile, Formal.LibrarySkill.vectorFile,
    Formal.RemoteAccess.vectorFile, Formal.RemoteDaemon.vectorFile, Formal.ContextBudget.vectorFile, Formal.SessionDeletion.vectorFile,
    Formal.AppNetwork.vectorFile, Formal.AppAccounts.vectorFile,
    Formal.ManuscriptProvenance.vectorFile, Formal.Workbench.MaterialCard.vectorFile, Formal.Workbench.GeneratedUi.vectorFile, Formal.SurfaceCopy.vectorFile, Formal.SurfaceApp.vectorFile, Formal.TaskBoard.vectorFile,
    Formal.WorkbenchModules.vectorFile, Formal.ManuscriptTypeset.vectorFile,
    Formal.ExternalPublish.vectorFile,
    Formal.AgUiProtocol.vectorFile,
    Formal.CapabilityEconomy.vectorFile, Formal.LiupeiGate.vectorFile,
    Formal.GitHubApp.vectorFile ]

def main (args : List String) : IO Unit :=
  Formal.writeVectorFiles (System.FilePath.mk (args.head?.getD "vectors")) manifest
