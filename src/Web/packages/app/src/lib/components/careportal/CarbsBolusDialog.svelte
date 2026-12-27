<script lang="ts">
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { BolusType } from "#lib/api/index.js";
  import { createEntry } from "#lib/api/entries.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { getWizardPreview } from "#lib/api/generated/cgmSims.generated.remote.js";
  import {
    getProfileSummary,
    editProfile,
  } from "#lib/api/generated/profiles.generated.remote.js";
  import { enterTherapySettings } from "#lib/api/generated/setupTherapies.generated.remote.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { toast } from "svelte-sonner";
  import Check from "@lucide/svelte/icons/check";
  import Droplet from "@lucide/svelte/icons/droplet";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Minus from "@lucide/svelte/icons/minus";
  import Plus from "@lucide/svelte/icons/plus";
  import Save from "@lucide/svelte/icons/save";
  import SlidersHorizontal from "@lucide/svelte/icons/sliders-horizontal";
  import Syringe from "@lucide/svelte/icons/syringe";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import Utensils from "@lucide/svelte/icons/utensils";
  import Wheat from "@lucide/svelte/icons/wheat";

  interface Props {
    open: boolean;
    onSaved?: () => void;
  }

  let { open = $bindable(false), onSaved }: Props = $props();

  type TabId = "wizard" | "carbs" | "bolus";

  const realtimeStore = getRealtimeStore();

  let activeTab = $state<TabId>("wizard");
  let submitting = $state(false);
  let confirmingBolus = $state(false);
  let editingRatios = $state(false);
  let savingRatios = $state(false);

  // Tab 1: Wizard state
  let wizardCarbs = $state(0);
  let wizardAdj = $state(0);
  let draftCr = $state<string>("10");
  let draftIsf = $state<string>("50");

  // Tab 2: Carbs-only state
  let manualCarbs = $state(15);
  let carbAbsorptionTime = $state(180);

  // Tab 3: Bolus-only state
  let manualBolus = $state(1.0);

  const profileQuery = getProfileSummary(undefined);
  const activeProfileName = $derived.by(() => {
    const summary = profileQuery.current;
    if (summary?.defaultProfileName) return summary.defaultProfileName;
    const settings = summary?.therapySettings ?? [];
    const def = settings.find((s) => s.isDefault) ?? settings[0];
    return def?.profileName ?? "Default";
  });
  const hasProfile = $derived((profileQuery.current?.therapySettings?.length ?? 0) > 0);
  const profileOrigin = $derived(
    (profileQuery.current?.origins ?? []).find((o) => o.profileName === activeProfileName),
  );
  const isProfileReadOnly = $derived(hasProfile && profileOrigin?.isEditable === false);
  const pumpEnabled = $derived.by(() => {
    const schedule = (profileQuery.current?.basalSchedules ?? []).find(
      (b) => b.profileName === activeProfileName,
    );
    return (schedule?.entries ?? []).some(
      (e) => typeof e.value === "number" && e.value > 0,
    );
  });
  const reservoirUnits = $derived(realtimeStore.currentReservoir);
  const reservoirBlocksBolus = $derived(
    pumpEnabled &&
      reservoirUnits != null &&
      pendingBolusUnits > 0 &&
      (reservoirUnits <= 0 || pendingBolusUnits > reservoirUnits),
  );

  const wizardQuery = $derived(
    open && activeTab === "wizard"
      ? getWizardPreview({ carbs: wizardCarbs, adjustment: wizardAdj })
      : null,
  );
  const wizardPreview = $derived(wizardQuery?.current);
  const recommendedBolus = $derived(wizardPreview?.recommendedBolus ?? 0);

  $effect(() => {
    if (!open) {
      activeTab = "wizard";
      submitting = false;
      confirmingBolus = false;
      editingRatios = false;
    }
  });

  function openRatiosEditor() {
    if (isProfileReadOnly) return;
    draftCr = String(wizardPreview?.cr ?? 10);
    draftIsf = String(wizardPreview?.isf ?? 50);
    editingRatios = true;
  }

  async function saveWizardRatios() {
    if (isProfileReadOnly) return;
    const crVal = Number(draftCr);
    const isfVal = Number(draftIsf);
    if (!draftCr || Number.isNaN(crVal) || crVal < 0.1 || crVal > 200) {
      toast.error("Inserisci un CR valido tra 0.1 e 200 g/U");
      return;
    }
    if (!draftIsf || Number.isNaN(isfVal) || isfVal < 1 || isfVal > 1000) {
      toast.error("Inserisci un ISF valido tra 1 e 1000 mg/dL/U");
      return;
    }

    savingRatios = true;
    try {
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
          carbRatio: [{ time: "00:00", value: crVal }],
          sensitivity: [{ time: "00:00", value: isfVal }],
        });
      } else {
        await enterTherapySettings({
          glucoseUnits: "mg/dl",
          basal: [],
          carbRatio: [{ time: "00:00", value: crVal }],
          sensitivity: [{ time: "00:00", value: isfVal }],
          targetRange: [],
        });
      }
      await profileQuery.refresh();
      await wizardQuery?.refresh();
      editingRatios = false;
      toast.success(`Parametri Wizard aggiornati (CR: ${crVal} g/U, ISF: ${isfVal} mg/dL/U)`);
    } catch (err) {
      toast.error(remoteErrorMessage(err, "Impossibile salvare CR e ISF"));
    } finally {
      savingRatios = false;
    }
  }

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

  function formatSignedUnits(val: number): string {
    const rounded = Math.round(val * 10) / 10;
    const sign = rounded > 0 ? "+" : "";
    return `${sign}${rounded.toFixed(1)}`;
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

  const pendingBolusUnits = $derived.by(() => {
    if (activeTab === "wizard") return recommendedBolus;
    if (activeTab === "bolus") return manualBolus;
    return 0;
  });

  const pendingCarbsGrams = $derived.by(() => {
    if (activeTab === "wizard") return wizardCarbs;
    if (activeTab === "carbs") return manualCarbs;
    return 0;
  });

  const canSubmit = $derived.by(() => {
    if (submitting || editingRatios || reservoirBlocksBolus) return false;
    if (activeTab === "wizard") return wizardCarbs > 0 || recommendedBolus > 0;
    if (activeTab === "carbs") return manualCarbs > 0;
    if (activeTab === "bolus") return manualBolus > 0;
    return false;
  });

  function handlePrimaryClick() {
    if (!canSubmit) return;
    if (pendingBolusUnits > 0 && !confirmingBolus) {
      confirmingBolus = true;
      return;
    }
    void executeSave();
  }

  async function executeSave() {
    if (submitting) return;
    submitting = true;
    const meta = commonMeta();

    try {
      const deliveredBolus = pendingBolusUnits;
      if (activeTab === "wizard") {
        if (wizardCarbs > 0 && recommendedBolus > 0) {
          await createEntry({
            kind: "meal",
            data: {
              ...meta,
              carbs: wizardCarbs,
              insulin: recommendedBolus,
              bolusType: BolusType.Normal,
            },
          });
          toast.success(
            `Pasto (${wizardCarbs}g CHO) e bolo (${recommendedBolus.toFixed(1)}U) registrati`,
          );
        } else if (wizardCarbs > 0) {
          await createEntry({
            kind: "carbs",
            data: {
              ...meta,
              carbs: wizardCarbs,
            },
          });
          toast.success(`Carboidrati (${wizardCarbs}g) registrati`);
        } else if (recommendedBolus > 0) {
          await createEntry({
            kind: "bolus",
            data: {
              ...meta,
              insulin: recommendedBolus,
              bolusType: BolusType.Normal,
            },
          });
          toast.success(`Bolo (${recommendedBolus.toFixed(1)}U) registrato`);
        }
        wizardCarbs = 0;
        wizardAdj = 0;
      } else if (activeTab === "carbs") {
        await createEntry({
          kind: "carbs",
          data: {
            ...meta,
            carbs: manualCarbs,
            absorptionTime: carbAbsorptionTime,
          },
        });
        toast.success(`Carboidrati (${manualCarbs}g) registrati`);
      } else if (activeTab === "bolus") {
        await createEntry({
          kind: "bolus",
          data: {
            ...meta,
            insulin: manualBolus,
            bolusType: BolusType.Normal,
          },
        });
        toast.success(`Bolo (${manualBolus.toFixed(1)}U) registrato`);
      }

      if (pumpEnabled && deliveredBolus > 0 && reservoirUnits != null) {
        realtimeStore.setCurrentReservoir(
          Math.max(0, Math.round((reservoirUnits - deliveredBolus) * 10) / 10),
        );
      }
      realtimeStore.treatmentRevision++;
      await realtimeStore.refreshCurrentTherapyState();
      confirmingBolus = false;
      open = false;
      onSaved?.();
    } catch (err) {
      toast.error(remoteErrorMessage(err, "Impossibile salvare il trattamento"));
    } finally {
      submitting = false;
    }
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Content class="max-w-lg p-0 overflow-hidden gap-0" showClose={false}>
    <Dialog.Title class="sr-only">Carbs & Bolus</Dialog.Title>

    <!-- Top Mode Switcher Tabs -->
    <div class="px-5 pt-4 pb-3 border-b bg-muted/30">
      <div class="grid grid-cols-3 gap-1.5 p-1 rounded-xl bg-muted border text-xs font-medium">
        <button
          type="button"
          onclick={() => {
            confirmingBolus = false;
            editingRatios = false;
            activeTab = "wizard";
          }}
          class="py-1.5 px-2 rounded-lg flex items-center justify-center gap-1.5 transition-colors {activeTab ===
          'wizard'
            ? 'bg-background text-foreground font-semibold shadow-xs'
            : 'text-muted-foreground hover:text-foreground'}"
        >
          <Utensils class="size-3.5" />
          <span>Meal</span>
        </button>

        <button
          type="button"
          onclick={() => {
            confirmingBolus = false;
            editingRatios = false;
            activeTab = "carbs";
          }}
          class="py-1.5 px-2 rounded-lg flex items-center justify-center gap-1.5 transition-colors {activeTab ===
          'carbs'
            ? 'bg-background text-foreground font-semibold shadow-xs'
            : 'text-muted-foreground hover:text-foreground'}"
        >
          <Wheat class="size-3.5" />
          <span>Solo Carbo</span>
        </button>

        <button
          type="button"
          onclick={() => {
            confirmingBolus = false;
            editingRatios = false;
            activeTab = "bolus";
          }}
          class="py-1.5 px-2 rounded-lg flex items-center justify-center gap-1.5 transition-colors {activeTab ===
          'bolus'
            ? 'bg-background text-foreground font-semibold shadow-xs'
            : 'text-muted-foreground hover:text-foreground'}"
        >
          <Syringe class="size-3.5" />
          <span>Solo Bolo</span>
        </button>
      </div>
    </div>

    <div class="p-5 space-y-4">
      {#if reservoirBlocksBolus && reservoirUnits != null}
        <div class="flex items-start gap-2 rounded-xl border border-destructive/50 bg-destructive/10 px-3.5 py-2.5 text-xs text-destructive">
          <TriangleAlert class="size-4 shrink-0 mt-0.5" />
          <div>
            {#if reservoirUnits <= 0}
              <strong>Serbatoio pompa vuoto (0.0 U).</strong> Ricarica il serbatoio dalla sezione Pump prima di erogare boli.
            {:else}
              <strong>Insulina insufficiente nel serbatoio ({reservoirUnits.toFixed(1)} U residue).</strong> Ricarica il serbatoio dalla sezione Pump o riduci il bolo.
            {/if}
          </div>
        </div>
      {/if}

      {#if confirmingBolus}
        <!-- Safety Confirmation View -->
        <div class="rounded-2xl border-2 border-primary/40 bg-primary/5 p-5 text-center space-y-3">
          <div class="mx-auto flex h-11 w-11 items-center justify-center rounded-full bg-primary/15 text-primary">
            <Droplet class="h-5 w-5" />
          </div>
          <div class="space-y-1">
            <p class="text-xs font-semibold uppercase tracking-wider text-muted-foreground">
              Conferma erogazione bolo
            </p>
            <p class="font-mono text-3xl font-black text-primary tabular-nums">
              {pendingBolusUnits.toFixed(1)} U
            </p>
            {#if pendingCarbsGrams > 0}
              <p class="text-sm text-muted-foreground">
                Associato a <strong class="text-foreground">{pendingCarbsGrams} g</strong> di carboidrati
              </p>
            {:else}
              <p class="text-sm text-muted-foreground">Bolo rapido di correzione</p>
            {/if}
          </div>
        </div>
      {:else if activeTab === "wizard"}
        <!-- TAB 1: BOLUS WIZARD -->
        <div class="space-y-3.5">
          <!-- Carbs Input -->
          <div class="rounded-xl border bg-muted/20 p-3.5 space-y-2.5">
            <Label for="wiz-carbs" class="text-xs font-semibold">Carboidrati pasto (g)</Label>

            <div class="flex items-center gap-2">
              <Button
                type="button"
                variant="outline"
                size="icon"
                class="h-10 w-10 shrink-0"
                onclick={() => (wizardCarbs = stepValue(wizardCarbs, -5, 0, 400, 0))}
              >
                <Minus class="size-4" />
              </Button>

              <div class="relative flex-1">
                <Input
                  id="wiz-carbs"
                  type="number"
                  min="0"
                  max="400"
                  step="5"
                  class="text-center font-mono text-xl font-bold h-10"
                  value={wizardCarbs}
                  oninput={(e) => {
                    const parsed = parseFloat((e.currentTarget as HTMLInputElement).value);
                    wizardCarbs = Number.isNaN(parsed) ? 0 : Math.max(0, Math.min(400, parsed));
                  }}
                />
                <span class="absolute right-3 top-1/2 -translate-y-1/2 text-xs text-muted-foreground font-mono">
                  g
                </span>
              </div>

              <Button
                type="button"
                variant="default"
                size="icon"
                class="h-10 w-10 shrink-0"
                onclick={() => (wizardCarbs = stepValue(wizardCarbs, 5, 0, 400, 0))}
              >
                <Plus class="size-4" />
              </Button>
            </div>

            <!-- Presets -->
            <div class="grid grid-cols-5 gap-1.5 pt-0.5">
              {#each [0, 15, 30, 60, 90] as preset (preset)}
                <button
                  type="button"
                  onclick={() => (wizardCarbs = preset)}
                  class="py-1 rounded-lg border text-xs font-mono transition-colors {wizardCarbs ===
                  preset
                    ? 'border-primary bg-primary/10 text-primary font-bold'
                    : 'bg-background hover:bg-accent text-muted-foreground'}"
                >
                  {preset}g
                </button>
              {/each}
            </div>
          </div>

          <!-- Manual Adjustment -->
          <div class="rounded-xl border bg-muted/20 p-3 flex items-center justify-between">
            <Label for="wiz-adj" class="text-xs font-semibold">
              Correzione manuale (Sport / Stress)
            </Label>

            <div class="flex items-center gap-2">
              <Button
                type="button"
                variant="outline"
                size="icon"
                class="h-8 w-8 shrink-0"
                onclick={() => (wizardAdj = stepValue(wizardAdj, -0.5, -20, 20, 1))}
              >
                <Minus class="size-3.5" />
              </Button>

              <div class="w-16 text-center font-mono text-sm font-bold tabular-nums">
                {formatSignedUnits(wizardAdj)} U
              </div>

              <Button
                type="button"
                variant="outline"
                size="icon"
                class="h-8 w-8 shrink-0"
                onclick={() => (wizardAdj = stepValue(wizardAdj, 0.5, -20, 20, 1))}
              >
                <Plus class="size-3.5" />
              </Button>
            </div>
          </div>

          <!-- Wizard CR / ISF Bar + Inline Editor (under manual correction) -->
          {#if editingRatios}
            <div class="rounded-xl border border-primary/40 bg-primary/5 p-3.5 space-y-3">
              <div class="flex items-center justify-between">
                <span class="text-xs font-semibold">
                  Parametri Calcolatore Meal (Profilo Terapia)
                </span>
                <span class="text-[11px] text-muted-foreground">
                  Indipendenti da CGMSIM
                </span>
              </div>

              <div class="grid grid-cols-2 gap-3">
                <div class="space-y-1">
                  <Label for="wiz-edit-cr" class="text-xs">CR (g/U)</Label>
                  <Input
                    id="wiz-edit-cr"
                    type="number"
                    min="0.1"
                    max="200"
                    step="0.5"
                    class="h-9 font-mono text-sm font-bold"
                    bind:value={draftCr}
                  />
                </div>
                <div class="space-y-1">
                  <Label for="wiz-edit-isf" class="text-xs">ISF (mg/dL/U)</Label>
                  <Input
                    id="wiz-edit-isf"
                    type="number"
                    min="1"
                    max="1000"
                    step="1"
                    class="h-9 font-mono text-sm font-bold"
                    bind:value={draftIsf}
                  />
                </div>
              </div>

              <div class="flex items-center justify-end gap-2">
                <Button
                  type="button"
                  variant="ghost"
                  size="xs"
                  disabled={savingRatios}
                  onclick={() => (editingRatios = false)}
                >
                  Annulla
                </Button>
                <Button
                  type="button"
                  size="xs"
                  disabled={savingRatios}
                  onclick={() => void saveWizardRatios()}
                >
                  {#if savingRatios}
                    <Loader2 class="mr-1.5 size-3.5 animate-spin" />
                    Salvataggio...
                  {:else}
                    <Save class="mr-1.5 size-3.5" />
                    Salva CR e ISF
                  {/if}
                </Button>
              </div>
            </div>
          {:else}
            <div class="flex items-center justify-between rounded-xl border bg-muted/30 px-3.5 py-2 text-xs">
              <div class="flex items-center gap-3 font-mono">
                <span>
                  <span class="text-muted-foreground">CR:</span>
                  <strong>{wizardPreview?.cr ?? 10}</strong> g/U
                </span>
                <span class="text-muted-foreground">•</span>
                <span>
                  <span class="text-muted-foreground">ISF:</span>
                  <strong>{wizardPreview?.isf ?? 50}</strong> mg/dL/U
                </span>
              </div>
              {#if isProfileReadOnly}
                <span class="text-[11px] text-muted-foreground">
                  Sola lettura{profileOrigin?.sourceName ? ` (${profileOrigin.sourceName})` : ""}
                </span>
              {:else}
                <Button
                  type="button"
                  variant="default"
                  size="xs"
                  class="h-7 gap-1 text-xs font-semibold"
                  onclick={openRatiosEditor}
                >
                  <SlidersHorizontal class="size-3" />
                  <span>CR / ISF</span>
                </Button>
              {/if}
            </div>
          {/if}

          <!-- Wizard Calculation Breakdown -->
          <div class="rounded-xl border bg-card p-3.5 space-y-2 text-xs font-mono">
            <div class="grid grid-cols-2 gap-2">
              <div class="flex items-center justify-between rounded-lg bg-muted/40 px-2.5 py-1.5">
                <span class="text-muted-foreground">Glicemia:</span>
                <span class="font-bold">{formatSignedUnits(wizardPreview?.bgUnits ?? 0)} U</span>
              </div>
              <div class="flex items-center justify-between rounded-lg bg-muted/40 px-2.5 py-1.5">
                <span class="text-muted-foreground">Pasto (CHO):</span>
                <span class="font-bold">{formatSignedUnits(wizardPreview?.choUnits ?? 0)} U</span>
              </div>
              <div class="flex items-center justify-between rounded-lg bg-muted/40 px-2.5 py-1.5">
                <span class="text-muted-foreground">COB attivi:</span>
                <span class="font-bold text-emerald-600 dark:text-emerald-400">
                  {formatSignedUnits(wizardPreview?.cobUnits ?? 0)} U
                </span>
              </div>
              <div class="flex items-center justify-between rounded-lg bg-muted/40 px-2.5 py-1.5">
                <span class="text-muted-foreground">IOB attiva:</span>
                <span class="font-bold text-sky-600 dark:text-sky-400">
                  {formatSignedUnits(wizardPreview?.iobUnits ?? 0)} U
                </span>
              </div>
            </div>

            <div class="flex items-center justify-between border-t pt-2.5 mt-1">
              <span class="font-sans text-sm font-semibold">Bolo consigliato</span>
              <span class="text-xl font-black text-primary tabular-nums">
                {recommendedBolus.toFixed(1)} U
              </span>
            </div>
          </div>
        </div>
      {:else if activeTab === "carbs"}
        <!-- TAB 2: CARBS ONLY -->
        <div class="space-y-4">
          <div class="rounded-xl border bg-muted/20 p-4 space-y-3">
            <Label for="manual-carbs" class="text-xs font-semibold">
              Quantità carboidrati (g)
            </Label>

            <div class="flex items-center gap-2">
              <Button
                type="button"
                variant="outline"
                size="icon"
                class="h-10 w-10 shrink-0"
                onclick={() => (manualCarbs = stepValue(manualCarbs, -5, 1, 400, 0))}
              >
                <Minus class="size-4" />
              </Button>

              <div class="relative flex-1">
                <Input
                  id="manual-carbs"
                  type="number"
                  min="1"
                  max="400"
                  step="5"
                  class="text-center font-mono text-2xl font-bold h-10"
                  value={manualCarbs}
                  oninput={(e) => {
                    const parsed = parseFloat((e.currentTarget as HTMLInputElement).value);
                    manualCarbs = Number.isNaN(parsed) ? 0 : Math.max(0, Math.min(400, parsed));
                  }}
                />
                <span class="absolute right-3 top-1/2 -translate-y-1/2 text-xs text-muted-foreground font-mono">
                  g
                </span>
              </div>

              <Button
                type="button"
                variant="default"
                size="icon"
                class="h-10 w-10 shrink-0"
                onclick={() => (manualCarbs = stepValue(manualCarbs, 5, 1, 400, 0))}
              >
                <Plus class="size-4" />
              </Button>
            </div>

            <!-- Quick presets with absorption speed -->
            <div class="grid grid-cols-2 gap-2 pt-1">
              <button
                type="button"
                onclick={() => {
                  manualCarbs = 15;
                  carbAbsorptionTime = 90;
                }}
                class="p-2.5 rounded-xl border text-left transition-colors {manualCarbs === 15 &&
                carbAbsorptionTime === 90
                  ? 'border-primary bg-primary/10'
                  : 'bg-background hover:bg-accent'}"
              >
                <div class="font-mono text-sm font-bold">15g Zuccheri rapidi</div>
                <div class="text-xs text-muted-foreground">Correzione ipo / Succo (90m)</div>
              </button>

              <button
                type="button"
                onclick={() => {
                  manualCarbs = 30;
                  carbAbsorptionTime = 180;
                }}
                class="p-2.5 rounded-xl border text-left transition-colors {manualCarbs === 30 &&
                carbAbsorptionTime === 180
                  ? 'border-primary bg-primary/10'
                  : 'bg-background hover:bg-accent'}"
              >
                <div class="font-mono text-sm font-bold">30g Snack / Spuntino</div>
                <div class="text-xs text-muted-foreground">Assorbimento medio (180m)</div>
              </button>
            </div>
          </div>
        </div>
      {:else if activeTab === "bolus"}
        <!-- TAB 3: BOLUS ONLY -->
        <div class="space-y-4">
          <div class="rounded-xl border bg-muted/20 p-4 space-y-3">
            <Label for="manual-bolus" class="text-xs font-semibold">
              Unità insulina rapida (U)
            </Label>

            <div class="flex items-center gap-2">
              <Button
                type="button"
                variant="outline"
                size="icon"
                class="h-10 w-10 shrink-0"
                onclick={() => (manualBolus = stepValue(manualBolus, -0.5, 0.1, 50, 1))}
              >
                <Minus class="size-4" />
              </Button>

              <div class="relative flex-1">
                <Input
                  id="manual-bolus"
                  type="number"
                  min="0.1"
                  max="50"
                  step="0.5"
                  class="text-center font-mono text-2xl font-bold h-10"
                  value={manualBolus}
                  oninput={(e) => {
                    const parsed = parseFloat((e.currentTarget as HTMLInputElement).value);
                    manualBolus = Number.isNaN(parsed) ? 0 : Math.max(0, Math.min(50, parsed));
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
                onclick={() => (manualBolus = stepValue(manualBolus, 0.5, 0.1, 50, 1))}
              >
                <Plus class="size-4" />
              </Button>
            </div>

            <div class="grid grid-cols-4 gap-1.5 pt-1">
              {#each [0.5, 1.0, 2.0, 4.0] as preset (preset)}
                <button
                  type="button"
                  onclick={() => (manualBolus = preset)}
                  class="py-1.5 rounded-lg border text-xs font-mono transition-colors {manualBolus ===
                  preset
                    ? 'border-primary bg-primary/10 text-primary font-bold'
                    : 'bg-background hover:bg-accent text-muted-foreground'}"
                >
                  {preset.toFixed(1)} U
                </button>
              {/each}
            </div>
          </div>
        </div>
      {/if}
    </div>

    <Dialog.Footer class="px-5 py-3.5 border-t bg-muted/30 flex items-center justify-between gap-2">
      {#if confirmingBolus}
        <Button
          type="button"
          variant="outline"
          disabled={submitting}
          onclick={() => (confirmingBolus = false)}
        >
          Indietro
        </Button>
        <Button
          type="button"
          disabled={submitting}
          onclick={() => void executeSave()}
          class="min-w-40"
        >
          {#if submitting}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Registrazione...
          {:else}
            <Check class="mr-2 h-4 w-4" />
            Conferma ed Eroga {pendingBolusUnits.toFixed(1)} U
          {/if}
        </Button>
      {:else}
        <Button
          type="button"
          variant="outline"
          disabled={submitting}
          onclick={() => (open = false)}
        >
          Annulla
        </Button>
        <Button
          type="button"
          disabled={!canSubmit}
          onclick={handlePrimaryClick}
          class="min-w-40"
        >
          {#if submitting}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Salvataggio...
          {:else if pendingBolusUnits > 0 && pendingCarbsGrams > 0}
            <Droplet class="mr-1.5 h-4 w-4" />
            Eroga {pendingBolusUnits.toFixed(1)} U ({pendingCarbsGrams}g CHO)
          {:else if pendingBolusUnits > 0}
            <Droplet class="mr-1.5 h-4 w-4" />
            Eroga {pendingBolusUnits.toFixed(1)} U
          {:else}
            <Check class="mr-1.5 h-4 w-4" />
            Registra {pendingCarbsGrams}g CHO
          {/if}
        </Button>
      {/if}
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
