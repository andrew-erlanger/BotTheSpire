import BotTheSpireSpec.TutorVisibility

/-!
# DojoSave — Formal Specification of `DojoSavePolicy.cs`

Models the 4-slot 1-to-1 save isolation architecture:

1. `VanillaSingleplayer` — the sacred native STS2 1P save (NEVER touched by Spire Dojo or Co-op AI).
2. `VanillaOrHybridMultiplayer` — the native STS2 Multiplayer save.
3. `CoopAiSquad` — isolated `<dataDir>/saved_ai_run.json`.
4. `SpireDojo` — isolated `<dataDir>/saved_dojo_run.json`.

plus the Harmony `SaveManager.SaveRun` / `SaveManager.DeleteCurrentRun` prefix contract in
`SpireDojoRun.cs` (which consults `ShouldRedirectNativeSingleplayerSaveToDojo` /
`ShouldAllowNativeSingleplayerSaveDeletion`) and the read-only legacy `fight_club_seed.txt`
seed migration (`ReadPersistedDojoSeedWithLegacyFallback`).

## Modelling notes
* A file-system path is modelled structurally as `⟨dir, file⟩`; `Path.Combine(dir, file)` renders
  as `dir ++ "/" ++ file` (vectors never use a trailing `/` on `dir`, and `file` never contains `/`).
  `Path.GetFullPath` is the identity on the absolute, already-normalised paths used here.
* `StringComparison.OrdinalIgnoreCase` is modelled as equality after ASCII `String.toLower`
  (identical to .NET for the ASCII paths in the vectors).
* `string.IsNullOrWhiteSpace` is modelled as `none` or all-`Char.isWhitespace`.
* A seed file system is a total lookup `FsPath → Option String` (`none` = file missing / unreadable).

Standalone Lean 4 core (no external libraries, complete constructive proofs).
-/

namespace BotTheSpireSpec.DojoSave

open BotTheSpireSpec.TutorVisibility (normalizeSeed)

/-- Exact mirror of `RunSaveSlot` (numeric values match the C# enum). -/
inductive RunSaveSlot where
  | VanillaSingleplayer
  | VanillaOrHybridMultiplayer
  | CoopAiSquad
  | SpireDojo
  deriving Repr, DecidableEq, BEq

def RunSaveSlot.toId : RunSaveSlot → Nat
  | .VanillaSingleplayer => 0
  | .VanillaOrHybridMultiplayer => 1
  | .CoopAiSquad => 2
  | .SpireDojo => 3

def RunSaveSlot.toName : RunSaveSlot → String
  | .VanillaSingleplayer => "VanillaSingleplayer"
  | .VanillaOrHybridMultiplayer => "VanillaOrHybridMultiplayer"
  | .CoopAiSquad => "CoopAiSquad"
  | .SpireDojo => "SpireDojo"

def savedDojoRunFileName : String := "saved_dojo_run.json"
def savedAiRunFileName : String := "saved_ai_run.json"
def dojoSeedFileName : String := "dojo_seed.txt"
def legacyFightClubSeedFileName : String := "fight_club_seed.txt"

/-- Structural file-system path `⟨dir, file⟩`. -/
structure FsPath where
  dir : String
  file : String
  deriving Repr, DecidableEq, BEq

/-- `Path.Combine(dir, file)` rendering used by the conformance vectors. -/
def FsPath.render (p : FsPath) : String := p.dir ++ "/" ++ p.file

/-- `StringComparison.OrdinalIgnoreCase` equality of two full paths. -/
def ciEq (a b : FsPath) : Bool :=
  a.dir.toLower == b.dir.toLower && a.file.toLower == b.file.toLower

/-- `string.IsNullOrWhiteSpace`. -/
def isBlank : Option String → Bool
  | none => true
  | some s => s.all Char.isWhitespace

/-- Shared shape of the four `Get*Path` helpers: blank data dir → `""` (modelled as `none`). -/
def pathIn (dataDir : Option String) (file : String) : Option FsPath :=
  match dataDir with
  | none => none
  | some d => if isBlank (some d) then none else some ⟨d, file⟩

/-- Exact mirror of `DojoSavePolicy.GetSavedDojoRunPath`. -/
def getSavedDojoRunPath (dataDir : Option String) : Option FsPath := pathIn dataDir savedDojoRunFileName
/-- Exact mirror of `DojoSavePolicy.GetSavedAiRunPath`. -/
def getSavedAiRunPath (dataDir : Option String) : Option FsPath := pathIn dataDir savedAiRunFileName
/-- Exact mirror of `DojoSavePolicy.GetDojoSeedPath`. -/
def getDojoSeedPath (dataDir : Option String) : Option FsPath := pathIn dataDir dojoSeedFileName
/-- Exact mirror of `DojoSavePolicy.GetLegacyFightClubSeedPath`. -/
def getLegacyFightClubSeedPath (dataDir : Option String) : Option FsPath :=
  pathIn dataDir legacyFightClubSeedFileName

/-- Exact mirror of `DojoSavePolicy.ResolveActiveSaveSlot`. -/
def resolveActiveSaveSlot (isSpireDojoActive isLocalCoopAiActive isMultiplayer : Bool) : RunSaveSlot :=
  if isSpireDojoActive then .SpireDojo
  else if isLocalCoopAiActive then .CoopAiSquad
  else if isMultiplayer then .VanillaOrHybridMultiplayer
  else .VanillaSingleplayer

/-- Exact mirror of `DojoSavePolicy.ShouldRedirectNativeSingleplayerSaveToDojo`. -/
def shouldRedirectNativeSingleplayerSaveToDojo (isSpireDojoActive : Bool) : Bool := isSpireDojoActive

/-- Exact mirror of `DojoSavePolicy.ShouldAllowNativeSingleplayerSaveDeletion`. -/
def shouldAllowNativeSingleplayerSaveDeletion (isSpireDojoActive : Bool) : Bool := !isSpireDojoActive

/-- Exact mirror of `DojoSavePolicy.IsDojoSaveIsolated` (`none` = null / whitespace path). -/
def isDojoSaveIsolated (dojoSavePath vanillaSavePath aiSquadSavePath : Option FsPath) : Bool :=
  match dojoSavePath with
  | none => false
  | some d =>
      if d.file.toLower != savedDojoRunFileName.toLower then false
      else if vanillaSavePath.any (ciEq d) then false
      else if aiSquadSavePath.any (ciEq d) then false
      else true

/-- Exact mirror of `DojoSavePolicy.ReadPersistedDojoSeedWithLegacyFallback`. -/
def readPersistedDojoSeedWithLegacyFallback
    (dataDir : Option String) (fs : FsPath → Option String) : Option String :=
  match dataDir with
  | none => none
  | some d =>
      if isBlank (some d) then none
      else
        match normalizeSeed (fs ⟨d, dojoSeedFileName⟩) with
        | some s => some s
        | none => normalizeSeed (fs ⟨d, legacyFightClubSeedFileName⟩)

/-- The complete set of paths the legacy migration ever touches (all reads; zero writes). -/
def seedMigrationTouchedPaths (dataDir : String) : List FsPath :=
  [⟨dataDir, dojoSeedFileName⟩, ⟨dataDir, legacyFightClubSeedFileName⟩]

/-! ### Harmony `SaveManager` prefix contract (`SpireDojoRun.SaveRunPrefix` / `DeleteCurrentRunPrefix`) -/

/-- Which file a native singleplayer `SaveManager.SaveRun` call ends up writing. -/
def nativeSaveRunWriteTarget (isSpireDojoActive : Bool) (dataDir : String) (vanilla1p : FsPath) : FsPath :=
  if shouldRedirectNativeSingleplayerSaveToDojo isSpireDojoActive then ⟨dataDir, savedDojoRunFileName⟩
  else vanilla1p

/-- Which file a native `SaveManager.DeleteCurrentRun` call ends up deleting. -/
def nativeDeleteTarget (isSpireDojoActive : Bool) (dataDir : String) (vanilla1p : FsPath) : FsPath :=
  if shouldAllowNativeSingleplayerSaveDeletion isSpireDojoActive then vanilla1p
  else ⟨dataDir, savedDojoRunFileName⟩

/-- The file each of the 4 slots persists to. -/
def slotSaveFile (slot : RunSaveSlot) (dataDir : String) (vanilla1p vanillaMp : FsPath) : FsPath :=
  match slot with
  | .VanillaSingleplayer => vanilla1p
  | .VanillaOrHybridMultiplayer => vanillaMp
  | .CoopAiSquad => ⟨dataDir, savedAiRunFileName⟩
  | .SpireDojo => ⟨dataDir, savedDojoRunFileName⟩

/-- A Vanilla 1P save file is "foreign" to BotTheSpire when it is not literally one of our 4 data files. -/
def isForeignToDataDir (vanilla1p : FsPath) : Prop :=
  vanilla1p.file.toLower ≠ savedDojoRunFileName.toLower ∧
  vanilla1p.file.toLower ≠ savedAiRunFileName.toLower ∧
  vanilla1p.file.toLower ≠ dojoSeedFileName.toLower ∧
  vanilla1p.file.toLower ≠ legacyFightClubSeedFileName.toLower

/-! ### Literal facts (kernel-evaluated; no `native_decide`)

Private helpers: they only restate string constants, so they are kept out of the public theorem
count, which lists behavioural invariants only. -/

private theorem dojo_file_lower : savedDojoRunFileName.toLower = savedDojoRunFileName := by decide +kernel
private theorem ai_file_lower : savedAiRunFileName.toLower = savedAiRunFileName := by decide +kernel
private theorem dojo_ne_ai_file : savedDojoRunFileName.toLower ≠ savedAiRunFileName.toLower := by decide +kernel
private theorem dojo_seed_ne_dojo_save : dojoSeedFileName.toLower ≠ savedDojoRunFileName.toLower := by decide +kernel
private theorem legacy_seed_ne_dojo_save :
    legacyFightClubSeedFileName.toLower ≠ savedDojoRunFileName.toLower := by decide +kernel

private theorem ciEq_file {a b : FsPath} (h : ciEq a b = true) : a.file.toLower = b.file.toLower := by
  unfold ciEq at h
  simp only [Bool.and_eq_true, beq_iff_eq] at h
  exact h.2

private theorem foreign_ne_dojo (d : String) (v : FsPath) (hV : isForeignToDataDir v) :
    v ≠ ⟨d, savedDojoRunFileName⟩ := by
  intro h; apply hV.1; rw [h]

private theorem foreign_ne_ai (d : String) (v : FsPath) (hV : isForeignToDataDir v) :
    v ≠ ⟨d, savedAiRunFileName⟩ := by
  intro h; apply hV.2.1; rw [h]

/-! ### Slot resolution theorems -/

/-- **Theorem**: an active Spire Dojo run ALWAYS owns the isolated `SpireDojo` slot. -/
theorem dojo_resolves_to_dojo_slot (coop mp : Bool) :
    resolveActiveSaveSlot true coop mp = .SpireDojo := by
  simp [resolveActiveSaveSlot]

/-- **Theorem**: Spire Dojo and Co-op AI NEVER resolve to the Vanilla 1P slot. -/
theorem dojo_or_coop_never_resolves_to_vanilla_1p (dojo coop mp : Bool) (h : dojo = true ∨ coop = true) :
    resolveActiveSaveSlot dojo coop mp ≠ .VanillaSingleplayer := by
  cases dojo <;> cases coop <;> cases mp <;> simp_all [resolveActiveSaveSlot]

/-- **Theorem**: the Vanilla 1P slot is selected iff the run is pure vanilla singleplayer. -/
theorem vanilla_1p_iff_pure_vanilla (dojo coop mp : Bool) :
    resolveActiveSaveSlot dojo coop mp = .VanillaSingleplayer ↔
      dojo = false ∧ coop = false ∧ mp = false := by
  cases dojo <;> cases coop <;> cases mp <;> simp [resolveActiveSaveSlot]

/-- **Theorem**: the 4 slots are 1-to-1 — distinct slots persist to pairwise-distinct files whenever
the two vanilla saves are foreign to the BotTheSpire data directory and distinct from each other. -/
theorem slot_files_one_to_one
    (dataDir : String) (v1 vmp : FsPath)
    (hV1 : isForeignToDataDir v1) (hVmp : isForeignToDataDir vmp) (hDistinct : v1 ≠ vmp)
    (s t : RunSaveSlot) (hst : s ≠ t) :
    slotSaveFile s dataDir v1 vmp ≠ slotSaveFile t dataDir v1 vmp := by
  have hda : savedDojoRunFileName ≠ savedAiRunFileName := by
    intro h; exact dojo_ne_ai_file (by rw [h])
  have h1d := foreign_ne_dojo dataDir v1 hV1
  have h1a := foreign_ne_ai dataDir v1 hV1
  have hmd := foreign_ne_dojo dataDir vmp hVmp
  have hma := foreign_ne_ai dataDir vmp hVmp
  intro heq
  cases s <;> cases t <;> simp only [slotSaveFile] at heq <;> first
    | exact hst rfl
    | exact hDistinct heq
    | exact hDistinct heq.symm
    | exact h1d heq | exact h1d heq.symm
    | exact h1a heq | exact h1a heq.symm
    | exact hmd heq | exact hmd heq.symm
    | exact hma heq | exact hma heq.symm
    | exact hda (FsPath.mk.inj heq).2
    | exact hda (FsPath.mk.inj heq).2.symm

/-! ### Overwrite / deletion isolation theorems -/

/-- **Theorem (`dojo_save_never_overwrites_vanilla_1p`)**: while Spire Dojo is active, the native
`SaveRun` is redirected to `saved_dojo_run.json`, which is never the Vanilla 1P file. -/
theorem dojo_save_never_overwrites_vanilla_1p
    (dataDir : String) (vanilla1p : FsPath) (hV : isForeignToDataDir vanilla1p) :
    nativeSaveRunWriteTarget true dataDir vanilla1p = ⟨dataDir, savedDojoRunFileName⟩ ∧
    nativeSaveRunWriteTarget true dataDir vanilla1p ≠ vanilla1p := by
  refine ⟨by simp [nativeSaveRunWriteTarget, shouldRedirectNativeSingleplayerSaveToDojo], ?_⟩
  simp only [nativeSaveRunWriteTarget, shouldRedirectNativeSingleplayerSaveToDojo, ite_true]
  intro h
  apply hV.1
  rw [← h]

/-- **Theorem (`dojo_delete_never_touches_vanilla_1p`)**: Victory / Defeat / Abandon inside Spire Dojo
deletes ONLY `saved_dojo_run.json`, never the Vanilla 1P save. -/
theorem dojo_delete_never_touches_vanilla_1p
    (dataDir : String) (vanilla1p : FsPath) (hV : isForeignToDataDir vanilla1p) :
    nativeDeleteTarget true dataDir vanilla1p = ⟨dataDir, savedDojoRunFileName⟩ ∧
    nativeDeleteTarget true dataDir vanilla1p ≠ vanilla1p := by
  refine ⟨by simp [nativeDeleteTarget, shouldAllowNativeSingleplayerSaveDeletion], ?_⟩
  simp only [nativeDeleteTarget, shouldAllowNativeSingleplayerSaveDeletion, Bool.not_true]
  intro h
  apply hV.1
  rw [← h]
  rfl

/-- **Theorem**: outside Spire Dojo the native save path is untouched (vanilla behaviour preserved). -/
theorem non_dojo_native_save_is_vanilla (dataDir : String) (vanilla1p : FsPath) :
    nativeSaveRunWriteTarget false dataDir vanilla1p = vanilla1p ∧
    nativeDeleteTarget false dataDir vanilla1p = vanilla1p := by
  simp [nativeSaveRunWriteTarget, nativeDeleteTarget,
    shouldRedirectNativeSingleplayerSaveToDojo, shouldAllowNativeSingleplayerSaveDeletion]

/-- **Theorem**: redirect and native-deletion are mutually exclusive for every run. -/
theorem redirect_xor_native_delete (dojo : Bool) :
    shouldRedirectNativeSingleplayerSaveToDojo dojo = !shouldAllowNativeSingleplayerSaveDeletion dojo := by
  cases dojo <;> rfl

/-! ### `IsDojoSaveIsolated` theorems -/

/-- **Theorem**: a `true` isolation verdict certifies the Dojo path is literally `saved_dojo_run.json`
and case-insensitively distinct from BOTH the Vanilla save and the Co-op AI save. -/
theorem isolated_implies_distinct (d : FsPath) (v a : Option FsPath)
    (h : isDojoSaveIsolated (some d) v a = true) :
    d.file.toLower = savedDojoRunFileName.toLower ∧
    (∀ vp, v = some vp → ciEq d vp = false) ∧
    (∀ ap, a = some ap → ciEq d ap = false) := by
  unfold isDojoSaveIsolated at h
  by_cases hf : (d.file.toLower != savedDojoRunFileName.toLower) = true
  · simp [hf] at h
  · simp only [hf, Bool.false_eq_true, ite_false] at h
    by_cases hv : v.any (ciEq d) = true
    · simp [hv] at h
    · simp only [hv, Bool.false_eq_true, ite_false] at h
      by_cases ha : a.any (ciEq d) = true
      · simp [ha] at h
      · refine ⟨?_, ?_, ?_⟩
        · simpa using hf
        · intro vp hvp; subst hvp; simpa using hv
        · intro ap hap; subst hap; simpa using ha

/-- **Theorem**: a null / whitespace Dojo path is NEVER reported as isolated (fail-closed). -/
theorem blank_dojo_path_never_isolated (v a : Option FsPath) :
    isDojoSaveIsolated none v a = false := rfl

/-- **Theorem (`canonical_dojo_save_isolated`)**: for every non-blank data dir and every Vanilla save
that is not itself named `saved_dojo_run.json`, the canonical Dojo path is isolated from both the
Vanilla save and the canonical Co-op AI save. -/
theorem canonical_dojo_save_isolated (d : String) (hd : isBlank (some d) = false) (vanilla : FsPath)
    (hV : vanilla.file.toLower ≠ savedDojoRunFileName.toLower) :
    isDojoSaveIsolated (getSavedDojoRunPath (some d)) (some vanilla) (getSavedAiRunPath (some d)) = true := by
  simp only [getSavedDojoRunPath, getSavedAiRunPath, pathIn, hd, Bool.false_eq_true, ite_false,
    isDojoSaveIsolated, bne_self_eq_false, Option.any_some]
  have hv : ciEq ⟨d, savedDojoRunFileName⟩ vanilla = false := by
    cases hc : ciEq ⟨d, savedDojoRunFileName⟩ vanilla
    · rfl
    · exact absurd (ciEq_file hc).symm hV
  have ha : ciEq ⟨d, savedDojoRunFileName⟩ ⟨d, savedAiRunFileName⟩ = false := by
    cases hc : ciEq ⟨d, savedDojoRunFileName⟩ ⟨d, savedAiRunFileName⟩
    · rfl
    · exact absurd (ciEq_file hc) dojo_ne_ai_file
  simp [hv, ha]

/-- **Theorem**: canonical Dojo and Co-op AI save paths are never equal (they can never clobber each other). -/
theorem dojo_and_ai_paths_never_collide (d : String) :
    getSavedDojoRunPath (some d) ≠ getSavedAiRunPath (some d) ∨ getSavedDojoRunPath (some d) = none := by
  unfold getSavedDojoRunPath getSavedAiRunPath pathIn
  by_cases hb : isBlank (some d) = true
  · right; simp [hb]
  · left
    simp only [hb, Bool.false_eq_true, ite_false, ne_eq, Option.some.injEq, FsPath.mk.injEq, true_and]
    intro h; exact dojo_ne_ai_file (by rw [h])

/-! ### Legacy `fight_club_seed.txt` migration theorems -/

/-- **Theorem (`legacy_migration_never_touches_vanilla_1p`)**: the seed migration reads ONLY the two
seed files inside the BotTheSpire data dir, so its result is invariant under ANY change to any other
file — in particular, the Vanilla 1P save is never read, written, or deleted. -/
theorem legacy_migration_depends_only_on_seed_files
    (d : String) (fs fs' : FsPath → Option String)
    (hAgree : ∀ p ∈ seedMigrationTouchedPaths d, fs p = fs' p) :
    readPersistedDojoSeedWithLegacyFallback (some d) fs =
      readPersistedDojoSeedWithLegacyFallback (some d) fs' := by
  have h1 := hAgree ⟨d, dojoSeedFileName⟩ (by simp [seedMigrationTouchedPaths])
  have h2 := hAgree ⟨d, legacyFightClubSeedFileName⟩ (by simp [seedMigrationTouchedPaths])
  simp [readPersistedDojoSeedWithLegacyFallback, h1, h2]

/-- **Theorem (`legacy_migration_never_touches_vanilla_1p`)**: no path touched by the migration is the
Vanilla 1P save (nor either isolated `.json` run save). -/
theorem legacy_migration_never_touches_vanilla_1p
    (d : String) (vanilla1p : FsPath) (hV : isForeignToDataDir vanilla1p) :
    ∀ p ∈ seedMigrationTouchedPaths d,
      p ≠ vanilla1p ∧ p.file.toLower ≠ savedDojoRunFileName.toLower ∧ p.dir = d := by
  intro p hp
  simp only [seedMigrationTouchedPaths, List.mem_cons, List.not_mem_nil, or_false] at hp
  rcases hp with rfl | rfl
  · refine ⟨?_, dojo_seed_ne_dojo_save, rfl⟩
    intro h; exact hV.2.2.1 (by rw [← h])
  · refine ⟨?_, legacy_seed_ne_dojo_save, rfl⟩
    intro h; exact hV.2.2.2 (by rw [← h])

/-- **Theorem**: a mutation of the Vanilla 1P save can never change the restored Dojo seed. -/
theorem vanilla_save_edit_never_changes_dojo_seed
    (d : String) (vanilla1p : FsPath) (hV : isForeignToDataDir vanilla1p)
    (fs : FsPath → Option String) (newContents : Option String) :
    readPersistedDojoSeedWithLegacyFallback (some d)
        (fun p => if p = vanilla1p then newContents else fs p) =
      readPersistedDojoSeedWithLegacyFallback (some d) fs := by
  apply legacy_migration_depends_only_on_seed_files
  intro p hp
  have := (legacy_migration_never_touches_vanilla_1p d vanilla1p hV p hp).1
  simp [this]

/-- **Theorem**: the new `dojo_seed.txt` always takes precedence over legacy `fight_club_seed.txt`. -/
theorem primary_seed_takes_precedence
    (d : String) (hd : isBlank (some d) = false) (fs : FsPath → Option String) (s : String)
    (hPrimary : normalizeSeed (fs ⟨d, dojoSeedFileName⟩) = some s) :
    readPersistedDojoSeedWithLegacyFallback (some d) fs = some s := by
  simp [readPersistedDojoSeedWithLegacyFallback, hd, hPrimary]

/-- **Theorem**: a blank data dir never resolves any seed (fail-closed). -/
theorem blank_data_dir_reads_nothing (fs : FsPath → Option String) :
    readPersistedDojoSeedWithLegacyFallback none fs = none := rfl

end BotTheSpireSpec.DojoSave
