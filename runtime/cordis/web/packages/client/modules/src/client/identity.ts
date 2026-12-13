/**
 * Host registration identity reconciliation for browser modules.
 *
 * The host roster gives every module row a generation (its registry-local
 * registration order) under one registry source incarnation; the boot graph and
 * the `client-modules/lifecycle` facts carry the same pair. Row generations are
 * comparable only inside one incarnation.
 *
 * This view tracks the **actual mounted entry lifecycle**, not the desired
 * graph: {@link ClientEntries} binds an identity when a new instance starts
 * applying and commits it only after its fiber is live; a torn-down instance
 * becomes a bounded tombstone (one per module id) so a graph removal that
 * arrived before its lifecycle notification can still be matched exactly.
 * Consumers (mode/view services) call {@link ClientModuleIdentity.classifyRemoval}
 * instead of comparing ids or browser-side scheduling counters themselves.
 *
 * An **exact instance handle** ({@link OwnerInstanceRegistration.instance}) is issued when
 * an instance starts applying and stays with that fiber across
 * {@link ClientModuleIdentity.adoptRegistration}: a registry restart refreshes the identity
 * but not the instance, so a consumer that captured the handle at registration still owns
 * the row when its removal arrives under the adopted identity. A replacement fiber gets a
 * new handle, so adoption never merges two instances.
 * @module @longe/client-modules/client/identity
 */
import type { BootManifest } from './manifest.ts'

/**
 * How one lifecycle removal relates to the identity this runtime observed:
 * - `removed`: the notification names the exact live instance (notification
 *   first), or the last retired instance under the current source incarnation
 *   (graph removal arrived first) — an explicit removal may be applied.
 * - `superseded`: a different generation of the same id is live (reinstall or
 *   replacement); a stale removal must not touch it.
 * - `foreign`: the notification belongs to another registry incarnation (stale
 *   host); it cannot describe a row of the current runtime.
 * - `unverifiable`: the named `(id, generation)` was never the live instance
 *   here (or one side omitted identity fields); the caller must not treat the
 *   notification as an exact removal.
 */
export type OwnerRemovalDecision = 'removed' | 'superseded' | 'foreign' | 'unverifiable'

/** Exact owner identity of one registered browser module. */
export interface OwnerRegistrationIdentity {
  /** Module id (graph row id / package name). */
  readonly id: string
  /** Registry instance that assigned the generation. */
  readonly sourceIncarnation: string
  /** Registration generation within that incarnation. */
  readonly generation: number
}

/**
 * Exact instance registration: the identity currently describing the instance plus an
 * opaque handle that is stable across identity adoption of the same live fiber.
 */
export interface OwnerInstanceRegistration {
  /** Opaque handle; equal only for the same live (or tombstoned) fiber. */
  readonly instance: object
  /** Identity the instance currently carries (refreshed by adoption). */
  readonly identity: OwnerRegistrationIdentity
}

/** One tracked instance: identity plus its exact-instance handle. */
interface TrackedInstance {
  readonly identity: OwnerRegistrationIdentity
  readonly instance: object
}

/** The manifest surface this view reads for the current graph incarnation. */
export interface OwnerIdentitySource {
  /** Latest applied host graph. */
  readonly manifest: BootManifest
}

/** One in-flight instance handover: the next instance and the one it replaces. */
interface PendingHandover {
  readonly next: TrackedInstance
  readonly previous: TrackedInstance | undefined
}

/**
 * Exact token of one in-flight handover, returned by
 * {@link ClientModuleIdentity.beginHandover} and required by its commit/abort.
 *
 * A token is **not** an owner identity: two handovers of the same module id that carry
 * byte-identical `(sourceIncarnation, generation)` still have different tokens, because
 * they describe different instances. The token is what lets a late settlement of an
 * older window prove it still owns the ledger instead of clearing a newer handover by id.
 */
export interface OwnerHandoverToken {
  /** Module id the handover was begun for. */
  readonly id: string
  /** Opaque exact-instance handle of the in-flight handover. */
  readonly instance: object
}

/**
 * Owner identity ledger over one module runtime.
 *
 * `beginHandover` binds the identity of an instance that is about to apply
 * (the plugin's own `apply` reads it) and returns the **exact handover token**;
 * `commitHandover` publishes it as live after the fiber is active; `abortHandover` drops
 * it without ever claiming the new generation is alive. Commit/abort/retire are
 * exact-instance scoped: a late settlement of an older window is a no-op once a newer
 * instance owns the id, even when both carry the same graph identity.
 * `retire` turns a torn-down instance into the id's
 * bounded tombstone. The ledger holds at most one live/pending identity and one
 * tombstone per module id — it is not an event log.
 */
export class ClientModuleIdentity {
  private readonly mounted = new Map<string, TrackedInstance>()
  private readonly pending = new Map<string, PendingHandover>()
  private readonly last = new Map<string, TrackedInstance>()

  /**
   * @param source - module runtime exposing the applied host manifest.
   */
  constructor(private readonly source: OwnerIdentitySource) {}

  /** Source incarnation of the applied graph; `undefined` when the host omits it. */
  get sourceIncarnation(): string | undefined {
    return this.source.manifest.sourceIncarnation
  }

  /**
   * Identity of the instance that is live, or being applied right now.
   * During a graph prefetch/deferred replacement the previous instance remains
   * visible; the new identity appears only once its handover starts.
   * @param id - module id (package name).
   * @returns the identity triple, or `undefined` when no instance is tracked.
   */
  registration(id: string): OwnerRegistrationIdentity | undefined {
    return (this.pending.get(id)?.next ?? this.mounted.get(id))?.identity
  }

  /**
   * Exact instance registration for the instance that is live or being applied: the
   * opaque handle a consumer can keep to recognize this fiber after identity adoption.
   * @param id - module id (package name).
   * @returns the handle and current identity, or `undefined` when no instance is tracked.
   */
  registrationHandle(id: string): OwnerInstanceRegistration | undefined {
    const tracked = this.pending.get(id)?.next ?? this.mounted.get(id)
    return tracked === undefined ? undefined : { instance: tracked.instance, identity: tracked.identity }
  }

  /**
   * Identity of the last successfully applied instance, ignoring an in-flight
   * handover (the replacement decision reads this view).
   * @param id - module id.
   * @returns the mounted identity, or `undefined`.
   */
  mountedRegistration(id: string): OwnerRegistrationIdentity | undefined {
    return this.mounted.get(id)?.identity
  }

  /**
   * Adopt the target identity for an instance whose code did not change. A registry
   * restart (new source incarnation) renumbers rows but keeps byte-identical artifacts;
   * the mounted fiber is still the exact instance, so refreshing the identity keeps the
   * document alive while late removal facts from the old incarnation become foreign.
   * The exact-instance handle is **kept**: adoption refreshes the identity of the same
   * fiber, it never merges or replaces an instance.
   * @param id - module id.
   * @param identity - exact identity from the target graph row.
   */
  adoptRegistration(id: string, identity: OwnerRegistrationIdentity): void {
    const mounted = this.mounted.get(id)
    if (this.pending.has(id) || mounted === undefined) return
    this.mounted.set(id, { identity, instance: mounted.instance })
  }

  /**
   * Bind the identity of an instance that is about to apply. The previous
   * instance stops being live at this point; it is restored as a tombstone when
   * the handover aborts.
   * @param id - module id.
   * @param identity - exact identity from the target graph row.
   * @returns the exact handover token; only this token may commit or abort it.
   */
  beginHandover(id: string, identity: OwnerRegistrationIdentity): OwnerHandoverToken {
    // A new fiber: it gets its own exact-instance handle, so a stale consumer handle
    // can never be mistaken for this generation.
    const next: TrackedInstance = { identity, instance: {} }
    this.pending.set(id, { next, previous: this.mounted.get(id) })
    this.mounted.delete(id)
    return { id, instance: next.instance }
  }

  /**
   * Whether this exact handover is still the one in flight. A settlement of an older
   * window uses it to stop tracking a record a newer handover already replaced.
   * @param token - token returned by {@link beginHandover}.
   * @returns `true` only while that exact handover is unresolved.
   */
  pendingHandoverIs(token: OwnerHandoverToken): boolean {
    return this.pending.get(token.id)?.next.instance === token.instance
  }

  /**
   * Exact token of the handover currently in flight, when there is one. The reconcile
   * decision uses it to tell a **pending** registration (the instance has not applied yet)
   * from a mounted one: the former can follow a new target identity in place, the latter
   * needs the replace/adopt contract.
   * @param id - module id.
   * @returns the in-flight token, or `undefined` when no handover is pending.
   */
  pendingHandoverToken(id: string): OwnerHandoverToken | undefined {
    const handover = this.pending.get(id)
    return handover === undefined ? undefined : { id, instance: handover.next.instance }
  }

  /**
   * Refresh the target identity of an **in-flight** handover without touching its instance.
   *
   * A pending instance has not applied yet, so a graph row that re-registers it under a new
   * generation (or a new source incarnation) can be followed in place: the fiber keeps its
   * exact-instance handle, the handover keeps its token, and the apply that runs later reads
   * the new identity. A token that no longer owns the ledger is a no-op.
   * @param token - token returned by {@link beginHandover}.
   * @param identity - exact identity from the target graph row.
   * @returns `true` when this exact handover was retargeted.
   */
  retargetHandover(token: OwnerHandoverToken, identity: OwnerRegistrationIdentity): boolean {
    const handover = this.pending.get(token.id)
    if (handover === undefined || handover.next.instance !== token.instance) return false
    this.pending.set(token.id, { next: { identity, instance: handover.next.instance }, previous: handover.previous })
    return true
  }

  /**
   * Publish the in-flight identity as the live instance after its fiber is
   * active. A token that no longer owns the ledger is a no-op, so a late window
   * can never commit (or clear) a newer handover.
   * @param token - token returned by {@link beginHandover}.
   * @returns `true` when this exact handover was committed.
   */
  commitHandover(token: OwnerHandoverToken): boolean {
    const handover = this.pending.get(token.id)
    if (handover === undefined || handover.next.instance !== token.instance) return false
    this.pending.delete(token.id)
    this.mounted.set(token.id, handover.next)
    this.last.delete(token.id)
    return true
  }

  /**
   * Drop an in-flight identity without claiming it is live (failed or cancelled
   * apply). The replaced instance, if any, becomes the id's tombstone. A token that
   * no longer owns the ledger is a no-op: an old record must not clear the pending
   * handover of a newer instance that shares the same module id.
   * @param token - token returned by {@link beginHandover}.
   * @returns `true` when this exact handover was aborted.
   */
  abortHandover(token: OwnerHandoverToken): boolean {
    const handover = this.pending.get(token.id)
    if (handover === undefined || handover.next.instance !== token.instance) return false
    this.pending.delete(token.id)
    if (handover.previous !== undefined) this.last.set(token.id, handover.previous)
    return true
  }

  /**
   * Retire the mounted instance after its entry fiber is torn down; the identity
   * stays as the id's bounded tombstone for late graph-removal reconciliation.
   * @param id - module id.
   * @param instance - exact handle captured before the teardown; when given, a ledger
   *   currently owned by a *different* instance is left untouched (a stale teardown of
   *   an older fiber must not retire the replacement that already took over).
   * @returns `true` when the ledger was retired by this call.
   */
  retire(id: string, instance?: object): boolean {
    if (instance !== undefined) {
      const tracked = (this.pending.get(id)?.next ?? this.mounted.get(id))?.instance
      if (tracked !== instance) return false
    }
    this.pending.delete(id)
    const previous = this.mounted.get(id)
    this.mounted.delete(id)
    if (previous !== undefined) this.last.set(id, previous)
    return true
  }

  /**
   * Whether a lifecycle removal names the exact instance behind a captured handle.
   *
   * The handle follows identity adoption of the same fiber: after a registry restart the
   * live instance carries the adopted identity, so a fact naming **that** identity is this
   * instance's own removal. A replacement fiber owns a different handle, and a fact whose
   * identity no longer matches the instance's current identity is not its removal.
   * @param instance - handle captured when the consumer registered its contribution.
   * @param id - module id named by the fact.
   * @param sourceIncarnation - fact's source incarnation, when the host provided one.
   * @param generation - fact's registration generation, when the host provided one.
   * @returns `true` only for the exact instance and its current identity.
   */
  ownsRegistration(
    instance: object,
    id: string,
    sourceIncarnation: string | undefined,
    generation: number | undefined,
  ): boolean {
    if (sourceIncarnation === undefined || generation === undefined) return false
    const tracked = this.pending.get(id)?.next ?? this.mounted.get(id) ?? this.last.get(id)
    if (tracked === undefined || tracked.instance !== instance) return false
    return tracked.identity.sourceIncarnation === sourceIncarnation
      && tracked.identity.generation === generation
  }

  /**
   * Compare one lifecycle removal with the identity this runtime observed.
   * @param id - module id named by the fact.
   * @param sourceIncarnation - fact's source incarnation, when the host provided one.
   * @param generation - fact's registration generation, when the host provided one.
   * @returns the decision documented on {@link OwnerRemovalDecision}.
   */
  classifyRemoval(id: string, sourceIncarnation: string | undefined, generation: number | undefined): OwnerRemovalDecision {
    if (sourceIncarnation === undefined || generation === undefined) return 'unverifiable'
    const current = (this.pending.get(id)?.next ?? this.mounted.get(id))?.identity
    if (current !== undefined) {
      // The live instance's own incarnation decides: a fact from another
      // registry incarnation cannot describe it (it is a stale host fact).
      if (current.sourceIncarnation !== sourceIncarnation) return 'foreign'
      return current.generation === generation ? 'removed' : 'superseded'
    }
    const retired = this.last.get(id)?.identity
    // Only the exact last live identity can be "the removed one": a graph gap
    // alone never proves that an older (or never observed) generation was
    // explicitly removed.
    if (retired !== undefined) {
      if (retired.sourceIncarnation !== sourceIncarnation) return 'foreign'
      return retired.generation === generation ? 'removed' : 'unverifiable'
    }
    // Nothing was ever observed for this id here: only a fact from another
    // incarnation than the applied graph is provably foreign.
    const graphIncarnation = this.source.manifest.sourceIncarnation
    return graphIncarnation !== undefined && graphIncarnation !== sourceIncarnation ? 'foreign' : 'unverifiable'
  }
}
