<script lang="ts">
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Progress } from "#lib/components/ui/progress/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { ReservoirReportKind } from "#lib/api/index.js";
  import { createEntry } from "#lib/api/entries.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import {
    getProfileSummary,
    editProfile,
  } from "#lib/api/generated/profiles.generated.remote.js";
  import { enterTherapySettings } from "#lib/api/generated/setupTherapies.generated.remote.js";
  import { create as createReservoirReport } from "#lib/api/generated/reservoirReports.generated.remote.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { timeStringToSeconds } from "#lib/utils/formatting.js";
  import { toast } from "svelte-sonner";
  import Calendar from "@lucide/svelte/icons/calendar";
  import Check from "@lucide/svelte/icons/check";
  import Droplet from "@lucide/svelte/icons/droplet";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Minus from "@lucide/svelte/icons/minus";
  import Plus from "@lucide/svelte/icons/plus";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import Save from "@lucide/svelte/icons/save";
  import Syringe from "@lucide/svelte/icons/syringe";

  interface Props {
    open: boolean;
    currentReservoir?: number | null;
    onSaved?: () => void;
  }

  let {
    open = $bindable(false),
    currentReservoir = null,
    onSaved,
  }: Props = $props();

  type BasalDrugCode = "GLA" | "DET" | "TOU" | "DEG";

  const basalInsulinTypes: Array<{
    code: BasalDrugCode;
    label: string;
    brand: string;
    kinetics: string;
  }> = [
    { code: "GLA", label: "Glargine", brand: "Lantus", kinetics: "24h" },
    { code: "DET", label: "Detemir", brand: "Levemir", kinetics: "16-24h" },
    { code: "TOU", label: "Toujeo", brand: "Glargine U300", kinetics: "24-36h" },
    { code: "DEG", label: "Degludec", brand: "Tresiba", kinetics: "42h" },
  ];

  const realtimeStore = getRealtimeStore();
  const profileQuery = getProfileSummary(undefined);
  const profileSummary = $derived(profileQuery.current);

  let pumpEnabled = $state(true);
  let pumpStateSynced = $state(false);
  let togglingPump = $state(false);
  let submitting = $state(false);
  let savingReservoir = $state(false);

  // MDI state (when pumpEnabled === false)
  let selectedBasalDrug = $state<BasalDrugCode>("GLA");
  let basalMdiUnits = $state(18);

  // Pump Basal Profile state (when pumpEnabled === true)
  let basalNight = $state(0.8);
  let basalMorning = $state(0.8);
  let basalAfternoon = $state(0.8);
  let basalEvening = $state(0.8);
  let basalInitialized = $state(false);

  // Pump Reservoir state
  let reservoirCapacity = $state<100 | 200 | 300>(200);
  const displayReservoir = $derived(
    realtimeStore.currentReservoir ?? currentReservoir,
  );
  const reservoirPct = $derived.by(() => {
    if (displayReservoir == null) return 0;
    const denom = Math.max(reservoirCapacity, displayReservoir, 100);
    return Math.min(100, Math.max(0, (displayReservoir / denom) * 100));
  });
  const isReservoirEmpty = $derived(displayReservoir != null && displayReservoir <= 0);
  const isReservoirLow = $derived(
    displayReservoir != null && displayReservoir > 0 && displayReservoir <= 20,
  );

  const activeProfileName = $derived.by(() => {
    if (profileSummary?.defaultProfileName) return profileSummary.defaultProfileName;
    const settings = profileSummary?.therapySettings ?? [];
    const def = settings.find((s) => s.isDefault) ?? settings[0];
    return def?.profileName ?? "Default";
  });
  const hasProfile = $derived((profileSummary?.therapySettings?.length ?? 0) > 0);
  const profileOrigin = $derived(
    (profileSummary?.origins ?? []).find((o) => o.profileName === activeProfileName),
  );
  const isProfileReadOnly = $derived(hasProfile && profileOrigin?.isEditable === false);

  const activeBasalScheduleEntries = $derived.by(() => {
    const schedule = (profileSummary?.basalSchedules ?? []).find(
      (b) => b.profileName === activeProfileName,
    );
    return schedule?.entries ?? [];
  });

  const hasActivePumpSchedule = $derived(
    activeBasalScheduleEntries.some((e) => typeof e.value === "number" && e.value > 0),
  );

  $effect(() => {
    if (!open) {
      pumpStateSynced = false;
      basalInitialized = false;
      submitting = false;
      return;
    }

    if (!pumpStateSynced) {
      void realtimeStore.refreshCurrentTherapyState();
    }

    if (profileSummary && !pumpStateSynced) {
      pumpEnabled = hasActivePumpSchedule;
      pumpStateSynced = true;
    }

    if (profileSummary && !basalInitialized) {
      const entries = activeBasalScheduleEntries;
      if (entries.some((e) => typeof e.value === "number" && e.value > 0)) {
        const rateAt = (hour: number) => {
          const targetSec = hour * 3600;
          let current = entries[0]?.value ?? 0.8;
          for (const e of entries) {
            const sec =
              e.timeAsSeconds ?? (e.time ? timeStringToSeconds(e.time) : 0);
            if (sec <= targetSec && typeof e.value === "number") {
              current = e.value;
            }
          }
          return Number(current.toFixed(2));
        };
        basalMorning = rateAt(6);
        basalAfternoon = rateAt(11);
        basalEvening = rateAt(18);
        basalNight = rateAt(23);
      }
      basalInitialized = true;
    }
  });

  function stepValue(
    current: number,
    delta: number,
    min: number,
    max: number,
    decimals: number,
  ): number {
    const factor = Math.pow(10, decimals);
    const next = Math.round((current + delta) * factor) / factor;
    return Math.max(min, Math.min(max, next));
  }

  function commonMeta() {
    const now = new Date();
    return {
      timestamp: now.toISOString(),
      utcOffset: -now.getTimezoneOffset(),
      app: "nocturne-careportal",
      dataSource: "manual",
    };
  }

  async function saveBasalSchedule(entries: Array<{ time: string; value: number }>) {
    await profileQuery.refresh();
    const summary = profileQuery.current;
    const settings = summary?.therapySettings ?? [];
    const currentProfile =
      (summary?.defaultProfileName
        ? settings.find((s) => s.profileName === summary.defaultProfileName)
        : undefined) ??
      settings.find((s) => s.isDefault) ??
      settings[0];

    if (currentProfile?.id) {
      await editProfile({
        profileName: currentProfile.profileName ?? activeProfileName,
        versionId: currentProfile.id,
        glucoseUnits: "mg/dl",
        basal: entries,
      });
    } else if (entries.some((e) => e.value > 0)) {
      await enterTherapySettings({
        glucoseUnits: "mg/dl",
        basal: entries,
        carbRatio: [],
        sensitivity: [],
        targetRange: [],
      });
    }
  }

  async function setPumpActiveState(nextEnabled: boolean) {
    if (togglingPump || submitting || isProfileReadOnly) return;
    togglingPump = true;
    pumpEnabled = nextEnabled;

    try {
      const meta = commonMeta();
      if (nextEnabled) {
        const morning = basalMorning > 0 ? basalMorning : 0.8;
        const afternoon = basalAfternoon > 0 ? basalAfternoon : 0.8;
        const evening = basalEvening > 0 ? basalEvening : 0.8;
        const night = basalNight > 0 ? basalNight : 0.8;
        await saveBasalSchedule([
          { time: "00:00", value: night },
          { time: "06:00", value: morning },
          { time: "11:00", value: afternoon },
          { time: "18:00", value: evening },
          { time: "23:00", value: night },
        ]);
        if (displayReservoir == null) {
          const snapshot = await createReservoirReport({
            units: reservoirCapacity,
            kind: ReservoirReportKind.Fill,
            timestamp: meta.timestamp,
            utcOffset: meta.utcOffset,
            app: meta.app,
          }).catch(() => null);
          if (snapshot?.reservoir != null) {
            realtimeStore.setCurrentReservoir(snapshot.reservoir);
          }
        }
        toast.success("Microinfusore attivato (Pump ON)");
      } else {
        await saveBasalSchedule([{ time: "00:00", value: 0 }]);
        toast.success("Microinfusore disattivato (Modalità Basali MDI)");
      }
      await profileQuery.refresh();
      realtimeStore.noteTreatmentWrite();
    } catch (err) {
      toast.error(remoteErrorMessage(err, "Impossibile cambiare modalità microinfusore"));
    } finally {
      togglingPump = false;
    }
  }

  async function handleRefillReservoir() {
    if (savingReservoir) return;
    savingReservoir = true;
    try {
      const meta = commonMeta();
      const snapshot = await createReservoirReport({
        units: reservoirCapacity,
        kind: ReservoirReportKind.Fill,
        timestamp: meta.timestamp,
        utcOffset: meta.utcOffset,
        app: meta.app,
      });
      realtimeStore.setCurrentReservoir(snapshot?.reservoir ?? reservoirCapacity);
      realtimeStore.treatmentRevision++;
      await realtimeStore.refreshCurrentTherapyState();
      toast.success(`Serbatoio ricaricato (${reservoirCapacity} U)`);
    } catch (err) {
      toast.error(remoteErrorMessage(err, "Impossibile registrare ricarica serbatoio"));
    } finally {
      savingReservoir = false;
    }
  }

  async function handlePrimarySave() {
    if (submitting || (pumpEnabled && isProfileReadOnly)) return;
    submitting = true;
    const meta = commonMeta();

    try {
      if (pumpEnabled) {
        await saveBasalSchedule([
          { time: "00:00", value: basalNight },
          { time: "06:00", value: basalMorning },
          { time: "11:00", value: basalAfternoon },
          { time: "18:00", value: basalEvening },
          { time: "23:00", value: basalNight },
        ]);
        await profileQuery.refresh();
        realtimeStore.noteTreatmentWrite();
        toast.success("Profilo basale aggiornato");
      } else {
        const noteText = `${selectedBasalDrug} ${basalMdiUnits}`;
        await createEntry({
          kind: "basalInjection",
          data: {
            ...meta,
            units: basalMdiUnits,
            notes: noteText,
          },
        });
        await createEntry({
          kind: "note",
          data: {
            ...meta,
            text: noteText,
            eventType: "Announcement",
            isAnnouncement: true,
          },
        });
        realtimeStore.noteTreatmentWrite();
        toast.success(`Basale (${selectedBasalDrug} ${basalMdiUnits} U) registrata`);
      }

      open = false;
      onSaved?.();
    } catch (err) {
      toast.error(remoteErrorMessage(err, "Impossibile salvare le impostazioni basali"));
    } finally {
      submitting = false;
    }
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Content class="max-w-lg p-0 overflow-hidden gap-0" showClose={false}>
    <Dialog.Title class="sr-only">
      {pumpEnabled ? "Pump Settings" : "Basal Settings"}
    </Dialog.Title>

    <!-- 1. TOP SECTION: PUMP ENABLED SWITCH -->
    <div class="px-5 py-3.5 border-b bg-muted/30 flex items-center justify-between gap-3">
      <div class="flex items-center gap-2.5">
        <span
          class="h-2.5 w-2.5 rounded-full {pumpEnabled
            ? 'bg-emerald-500'
            : 'bg-amber-500'}"
        ></span>
        <div>
          <Label for="pump-enabled-switch" class="text-sm font-bold leading-tight cursor-pointer">
            Pump
          </Label>
          <div class="text-xs text-muted-foreground">
            {pumpEnabled
              ? "Infusione basale continua a fasce orarie"
              : "Iniezioni di insulina basale lenta (GLA / DET / TOU / DEG)"}
          </div>
        </div>
      </div>

      <div class="flex items-center gap-2 shrink-0">
        {#if togglingPump}
          <Loader2 class="size-3.5 animate-spin text-muted-foreground" />
        {/if}
        <span
          class="font-mono text-xs font-semibold {pumpEnabled
            ? 'text-emerald-600 dark:text-emerald-400'
            : 'text-muted-foreground'}"
        >
          {pumpEnabled ? "ON" : "OFF"}
        </span>
        <Switch
          id="pump-enabled-switch"
          checked={pumpEnabled}
          disabled={togglingPump || isProfileReadOnly}
          onCheckedChange={(checked) => void setPumpActiveState(checked)}
        />
      </div>
    </div>

    <!-- 2. BODY CONTENT -->
    <div class="p-5 space-y-4 max-h-[78vh] overflow-y-auto">
      {#if isProfileReadOnly}
        <div class="rounded-xl border border-amber-500/40 bg-amber-500/10 px-3.5 py-2.5 text-xs text-amber-800 dark:text-amber-300">
          Profilo terapia sincronizzato{profileOrigin?.sourceName ? ` (${profileOrigin.sourceName})` : ""}: le impostazioni Pump/Basali sono in sola lettura qui.
        </div>
      {/if}
      {#if !pumpEnabled}
        <!-- ============================================== -->
        <!-- PUMP OFF: 4 BASALI + QTA DA EROGARE            -->
        <!-- ============================================== -->
        <div class="rounded-xl border bg-muted/20 p-3.5 space-y-3">
          <div class="flex items-center justify-between">
            <span class="text-xs font-semibold flex items-center gap-1.5">
              <Syringe class="size-3.5 text-primary" />
              Seleziona Insulina Basale
            </span>
            <span class="font-mono text-xs text-muted-foreground">
              Codice: <strong class="text-foreground">{selectedBasalDrug} {basalMdiUnits}</strong>
            </span>
          </div>

          <!-- 4 Basal Insulin Cards -->
          <div class="grid grid-cols-2 sm:grid-cols-4 gap-2">
            {#each basalInsulinTypes as item (item.code)}
              <button
                type="button"
                onclick={() => (selectedBasalDrug = item.code)}
                class="rounded-xl border p-2.5 text-left transition-all {selectedBasalDrug ===
                item.code
                  ? 'border-primary bg-primary/10 ring-1 ring-primary'
                  : 'bg-background hover:bg-accent'}"
              >
                <div class="flex items-center justify-between">
                  <span class="font-mono text-xs font-black text-primary">{item.code}</span>
                  <span class="font-mono text-[10px] text-muted-foreground">{item.kinetics}</span>
                </div>
                <div class="text-xs font-bold mt-1">{item.label}</div>
                <div class="text-[11px] text-muted-foreground truncate">{item.brand}</div>
              </button>
            {/each}
          </div>

          <!-- Basal Units Stepper -->
          <div class="pt-1 space-y-2">
            <Label for="mdi-units" class="text-xs font-semibold">
              Quantità da erogare (U)
            </Label>

            <div class="flex items-center gap-2">
              <Button
                type="button"
                variant="outline"
                size="icon"
                class="h-10 w-10 shrink-0"
                onclick={() => (basalMdiUnits = stepValue(basalMdiUnits, -1, 1, 100, 0))}
              >
                <Minus class="size-4" />
              </Button>

              <div class="relative flex-1">
                <Input
                  id="mdi-units"
                  type="number"
                  min="1"
                  max="100"
                  step="1"
                  class="text-center font-mono text-xl font-bold h-10"
                  value={basalMdiUnits}
                  oninput={(e) => {
                    const parsed = parseInt((e.currentTarget as HTMLInputElement).value, 10);
                    basalMdiUnits = Number.isNaN(parsed)
                      ? 1
                      : Math.max(1, Math.min(100, parsed));
                  }}
                />
                <span class="absolute right-3 top-1/2 -translate-y-1/2 text-xs text-muted-foreground font-mono">
                  U
                </span>
              </div>

              <Button
                type="button"
                variant="default"
                size="icon"
                class="h-10 w-10 shrink-0"
                onclick={() => (basalMdiUnits = stepValue(basalMdiUnits, 1, 1, 100, 0))}
              >
                <Plus class="size-4" />
              </Button>
            </div>

            <!-- Presets -->
            <div class="grid grid-cols-4 gap-1.5">
              {#each [10, 15, 20, 25] as preset (preset)}
                <button
                  type="button"
                  onclick={() => (basalMdiUnits = preset)}
                  class="py-1 rounded-lg border text-xs font-mono transition-colors {basalMdiUnits ===
                  preset
                    ? 'border-primary bg-primary/10 text-primary font-bold'
                    : 'bg-background hover:bg-accent text-muted-foreground'}"
                >
                  {preset} U
                </button>
              {/each}
            </div>
          </div>
        </div>
      {:else}
        <!-- ============================================== -->
        <!-- PUMP ON: PROFILI BASALI + SERBATOIO            -->
        <!-- ============================================== -->

        <!-- 1. Basal Profile (4 time blocks) -->
        <div class="rounded-xl border bg-muted/20 p-3.5 space-y-3">
          <div class="flex items-center justify-between">
            <span class="text-xs font-semibold flex items-center gap-1.5">
              <Calendar class="size-3.5 text-primary" />
              Profilo Basale ({activeProfileName})
            </span>
            <span class="font-mono text-xs text-muted-foreground">U/h</span>
          </div>

          <div class="grid grid-cols-2 gap-2.5">
            <!-- Morning 06-11 -->
            <div class="rounded-lg border bg-background p-2.5 space-y-1.5">
              <div class="text-[11px] font-medium text-muted-foreground">Mattina (06:00 - 11:00)</div>
              <div class="flex items-center justify-between gap-1">
                <Button
                  type="button"
                  variant="outline"
                  size="icon"
                  class="h-7 w-7"
                  onclick={() => (basalMorning = stepValue(basalMorning, -0.05, 0, 20, 2))}
                >
                  <Minus class="size-3" />
                </Button>
                <span class="font-mono text-sm font-bold tabular-nums">
                  {basalMorning.toFixed(2)}
                </span>
                <Button
                  type="button"
                  variant="outline"
                  size="icon"
                  class="h-7 w-7"
                  onclick={() => (basalMorning = stepValue(basalMorning, 0.05, 0, 20, 2))}
                >
                  <Plus class="size-3" />
                </Button>
              </div>
            </div>

            <!-- Afternoon 11-18 -->
            <div class="rounded-lg border bg-background p-2.5 space-y-1.5">
              <div class="text-[11px] font-medium text-muted-foreground">Pomeriggio (11:00 - 18:00)</div>
              <div class="flex items-center justify-between gap-1">
                <Button
                  type="button"
                  variant="outline"
                  size="icon"
                  class="h-7 w-7"
                  onclick={() => (basalAfternoon = stepValue(basalAfternoon, -0.05, 0, 20, 2))}
                >
                  <Minus class="size-3" />
                </Button>
                <span class="font-mono text-sm font-bold tabular-nums">
                  {basalAfternoon.toFixed(2)}
                </span>
                <Button
                  type="button"
                  variant="outline"
                  size="icon"
                  class="h-7 w-7"
                  onclick={() => (basalAfternoon = stepValue(basalAfternoon, 0.05, 0, 20, 2))}
                >
                  <Plus class="size-3" />
                </Button>
              </div>
            </div>

            <!-- Evening 18-23 -->
            <div class="rounded-lg border bg-background p-2.5 space-y-1.5">
              <div class="text-[11px] font-medium text-muted-foreground">Sera (18:00 - 23:00)</div>
              <div class="flex items-center justify-between gap-1">
                <Button
                  type="button"
                  variant="outline"
                  size="icon"
                  class="h-7 w-7"
                  onclick={() => (basalEvening = stepValue(basalEvening, -0.05, 0, 20, 2))}
                >
                  <Minus class="size-3" />
                </Button>
                <span class="font-mono text-sm font-bold tabular-nums">
                  {basalEvening.toFixed(2)}
                </span>
                <Button
                  type="button"
                  variant="outline"
                  size="icon"
                  class="h-7 w-7"
                  onclick={() => (basalEvening = stepValue(basalEvening, 0.05, 0, 20, 2))}
                >
                  <Plus class="size-3" />
                </Button>
              </div>
            </div>

            <!-- Night 23-06 -->
            <div class="rounded-lg border bg-background p-2.5 space-y-1.5">
              <div class="text-[11px] font-medium text-muted-foreground">Notte (23:00 - 06:00)</div>
              <div class="flex items-center justify-between gap-1">
                <Button
                  type="button"
                  variant="outline"
                  size="icon"
                  class="h-7 w-7"
                  onclick={() => (basalNight = stepValue(basalNight, -0.05, 0, 20, 2))}
                >
                  <Minus class="size-3" />
                </Button>
                <span class="font-mono text-sm font-bold tabular-nums">
                  {basalNight.toFixed(2)}
                </span>
                <Button
                  type="button"
                  variant="outline"
                  size="icon"
                  class="h-7 w-7"
                  onclick={() => (basalNight = stepValue(basalNight, 0.05, 0, 20, 2))}
                >
                  <Plus class="size-3" />
                </Button>
              </div>
            </div>
          </div>
        </div>

        <!-- 2. Reservoir (Serbatoio) -->
        <div
          class="rounded-xl border p-3.5 space-y-2.5 {isReservoirEmpty
            ? 'border-destructive/50 bg-destructive/5'
            : isReservoirLow
              ? 'border-amber-500/50 bg-amber-500/5'
              : 'bg-muted/20'}"
        >
          <div class="flex items-center justify-between gap-2">
            <span class="text-xs font-semibold flex items-center gap-1.5">
              <Droplet
                class="size-3.5 {isReservoirEmpty
                  ? 'text-destructive'
                  : isReservoirLow
                    ? 'text-amber-500'
                    : 'text-sky-600 dark:text-sky-400'}"
              />
              Serbatoio Insulina
            </span>
            <div class="flex items-center gap-1.5 font-mono text-xs">
              <span class="text-muted-foreground">Residuo:</span>
              <strong
                class="tabular-nums {isReservoirEmpty
                  ? 'text-destructive'
                  : isReservoirLow
                    ? 'text-amber-600 dark:text-amber-400'
                    : ''}"
              >
                {displayReservoir != null ? `${displayReservoir.toFixed(1)} U` : "N/D"}
              </strong>
              {#if isReservoirEmpty}
                <span class="rounded bg-destructive/15 px-1.5 py-0.5 text-[10px] font-bold text-destructive">
                  VUOTO
                </span>
              {:else if isReservoirLow}
                <span class="rounded bg-amber-500/15 px-1.5 py-0.5 text-[10px] font-bold text-amber-600 dark:text-amber-400">
                  BASSO
                </span>
              {/if}
            </div>
          </div>

          {#if displayReservoir != null}
            <Progress value={reservoirPct} class="h-1.5" />
          {/if}

          <div class="flex items-center justify-between gap-2">
            <div class="grid grid-cols-3 gap-1.5 flex-1">
              {#each [100, 200, 300] as const as cap (cap)}
                <button
                  type="button"
                  onclick={() => (reservoirCapacity = cap)}
                  class="py-1.5 rounded-lg border text-xs font-mono transition-colors {reservoirCapacity ===
                  cap
                    ? 'border-sky-600 bg-sky-600/10 text-sky-700 dark:text-sky-300 font-bold'
                    : 'bg-background hover:bg-accent text-muted-foreground'}"
                >
                  {cap} U
                </button>
              {/each}
            </div>

            <Button
              type="button"
              variant="default"
              size="xs"
              class="h-8 px-3 text-xs font-semibold shrink-0 bg-sky-600 hover:bg-sky-700 text-white border-transparent"
              disabled={savingReservoir}
              onclick={() => void handleRefillReservoir()}
            >
              {#if savingReservoir}
                <Loader2 class="mr-1.5 size-3.5 animate-spin" />
              {:else}
                <RefreshCw class="mr-1.5 size-3.5" />
              {/if}
              Ricarica {reservoirCapacity} U
            </Button>
          </div>
        </div>
      {/if}
    </div>

    <!-- 3. FOOTER -->
    <Dialog.Footer class="px-5 py-3.5 border-t bg-muted/30 flex items-center justify-between gap-2">
      <Button
        type="button"
        variant="outline"
        disabled={submitting}
        onclick={() => (open = false)}
      >
        Chiudi
      </Button>

      {#if !(pumpEnabled && isProfileReadOnly)}
      <Button
        type="button"
        disabled={submitting}
        onclick={() => void handlePrimarySave()}
        class="min-w-44"
      >
        {#if submitting}
          <Loader2 class="mr-2 h-4 w-4 animate-spin" />
          Salvataggio...
        {:else if pumpEnabled}
          <Save class="mr-1.5 h-4 w-4" />
          Salva Profilo Basale
        {:else}
          <Check class="mr-1.5 h-4 w-4" />
          Eroga {selectedBasalDrug} {basalMdiUnits} U
        {/if}
      </Button>
      {/if}
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
