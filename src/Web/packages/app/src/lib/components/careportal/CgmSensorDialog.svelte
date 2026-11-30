<script lang="ts">
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Progress } from "#lib/components/ui/progress/index.js";
  import {
    DeviceEventType,
    LegacyConsumableKind,
    TrackerCategory,
  } from "#lib/api/index.js";
  import { createEntry } from "#lib/api/entries.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { formatLocale } from "#lib/utils/formatting.js";
  import {
    ageHoursSince,
    formatAge,
  } from "#lib/components/trackers/age.svelte.js";
  import { toast } from "svelte-sonner";
  import Cpu from "@lucide/svelte/icons/cpu";
  import Hourglass from "@lucide/svelte/icons/hourglass";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";

  interface Props {
    open: boolean;
    onSaved?: () => void;
  }

  let { open = $bindable(false), onSaved }: Props = $props();

  const SENSOR_LIFESPAN_HOURS = 10 * 24; // 10 days (240 hours)
  const SENSOR_WARMUP_HOURS = 0.5; // 30 minutes warm-up after sensor change

  const realtimeStore = getRealtimeStore();
  let savingSensor = $state(false);
  let localSensorChangedAtMs = $state<number | null>(null);

  const sensorInfo = $derived.by(() => {
    const now = realtimeStore.now;

    // Gather latest sensor start/change timestamp across all sources
    const candidateTimestamps: number[] = [];

    if (localSensorChangedAtMs !== null) {
      candidateTimestamps.push(localSensorChangedAtMs);
    }

    // 1. Recent deviceEvents in realtimeStore
    for (const ev of realtimeStore.deviceEvents) {
      if (
        (ev.eventType === DeviceEventType.SensorStart ||
          ev.eventType === DeviceEventType.SensorChange) &&
        typeof ev.mills === "number" &&
        ev.mills > 0
      ) {
        candidateTimestamps.push(ev.mills);
      }
    }

    // 2. Active tracker instance for Sensor
    const sensorTracker = realtimeStore.trackerInstances.find((inst) => {
      const def = realtimeStore.trackerDefinitions.find((d) => d.id === inst.definitionId);
      return (inst.category ?? def?.category) === TrackerCategory.Sensor;
    });
    if (sensorTracker?.startedAt) {
      const ts = new Date(sensorTracker.startedAt).getTime();
      if (!Number.isNaN(ts)) candidateTimestamps.push(ts);
    }

    // 3. Legacy fallback for Sensor
    const sensorFallback = realtimeStore.legacyFallbacks.find(
      (f) => f.kind === LegacyConsumableKind.Sensor,
    );
    if (sensorFallback?.latestEventAt) {
      const ts = new Date(sensorFallback.latestEventAt).getTime();
      if (!Number.isNaN(ts)) candidateTimestamps.push(ts);
    } else if (sensorFallback?.ageHours != null) {
      candidateTimestamps.push(now - sensorFallback.ageHours * 3600_000);
    }

    const latestStartedAtMs =
      candidateTimestamps.length > 0 ? Math.max(...candidateTimestamps) : null;

    if (latestStartedAtMs === null) {
      return {
        hasEvent: false,
        ageHours: 0,
        remainingHours: SENSOR_LIFESPAN_HOURS,
        startedAtMs: null,
        expiresAtMs: null,
        isWarmup: false,
        warmupRemainingMin: 0,
        isExpired: false,
        progressPct: 0,
      };
    }

    const ageHours = Math.max(0, ageHoursSince(new Date(latestStartedAtMs).toISOString(), now) ?? 0);
    const remainingHours = SENSOR_LIFESPAN_HOURS - ageHours;
    const expiresAtMs = latestStartedAtMs + SENSOR_LIFESPAN_HOURS * 3600_000;
    const isWarmup = ageHours < SENSOR_WARMUP_HOURS;
    const warmupRemainingMin = isWarmup
      ? Math.max(1, Math.ceil((SENSOR_WARMUP_HOURS - ageHours) * 60))
      : 0;
    const isExpired = remainingHours <= 0;

    return {
      hasEvent: true,
      ageHours,
      remainingHours,
      startedAtMs: latestStartedAtMs,
      expiresAtMs,
      isWarmup,
      warmupRemainingMin,
      isExpired,
      progressPct: Math.min(100, Math.max(0, (ageHours / SENSOR_LIFESPAN_HOURS) * 100)),
    };
  });

  async function handleChangeSensor() {
    if (savingSensor) return;
    savingSensor = true;
    try {
      const now = new Date();
      await createEntry({
        kind: "deviceEvent",
        data: {
          timestamp: now.toISOString(),
          utcOffset: -now.getTimezoneOffset(),
          app: "nocturne-careportal",
          dataSource: "manual",
          eventType: DeviceEventType.SensorChange,
          notes: "Sensor Change (10d)",
        },
      });
      localSensorChangedAtMs = now.getTime();
      realtimeStore.noteTreatmentWrite();
      toast.success(
        "Sensore CGM sostituito (avvio riscaldamento di 30 minuti, durata 10 giorni)",
      );
      onSaved?.();
    } catch (err) {
      toast.error(remoteErrorMessage(err, "Impossibile registrare il cambio sensore"));
    } finally {
      savingSensor = false;
    }
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Content class="max-w-md p-0 overflow-hidden gap-0" showClose={false}>
    <Dialog.Title class="sr-only">CGM Sensor</Dialog.Title>

    <div class="p-5 space-y-4">
      <div class="rounded-xl border bg-muted/20 p-4 space-y-3.5">
        <div class="flex items-center justify-between gap-2">
          <span class="text-sm font-bold flex items-center gap-2">
            <Cpu class="size-4 text-primary" />
            Sensore CGM (10 giorni)
          </span>

          {#if !sensorInfo.hasEvent}
            <span class="font-mono text-xs text-muted-foreground">
              Durata: 10 giorni
            </span>
          {:else if sensorInfo.isWarmup}
            <span class="inline-flex items-center gap-1 font-mono text-xs font-semibold text-amber-600 dark:text-amber-400">
              <Hourglass class="size-3.5" />
              Warm-up ({sensorInfo.warmupRemainingMin} min)
            </span>
          {:else if sensorInfo.isExpired}
            <span class="inline-flex items-center gap-1 font-mono text-xs font-semibold text-destructive">
              <TriangleAlert class="size-3.5" />
              Scaduto
            </span>
          {:else}
            <span class="font-mono text-xs font-semibold text-emerald-600 dark:text-emerald-400">
              Scade tra {formatAge(sensorInfo.remainingHours)}
            </span>
          {/if}
        </div>

        {#if sensorInfo.hasEvent}
          <div class="space-y-2">
            <Progress value={sensorInfo.progressPct} class="h-2" />

            <div class="flex items-center justify-between text-xs text-muted-foreground font-mono">
              <span>Attivo da: {formatAge(sensorInfo.ageHours)}</span>
              {#if sensorInfo.expiresAtMs}
                <span>
                  Scadenza:
                  {new Date(sensorInfo.expiresAtMs).toLocaleString(formatLocale(), {
                    day: "2-digit",
                    month: "short",
                    hour: "2-digit",
                    minute: "2-digit",
                  })}
                </span>
              {/if}
            </div>
          </div>

          {#if sensorInfo.isWarmup}
            <div class="rounded-lg border border-amber-500/40 bg-amber-500/10 px-3 py-2 text-xs text-amber-700 dark:text-amber-300">
              Riscaldamento sensore in corso: il simulatore CGMSIM non invierà letture per 30 minuti dal cambio.
            </div>
          {:else if sensorInfo.isExpired}
            <div class="rounded-lg border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs text-destructive">
              Il sensore ha superato i 10 giorni di durata: il simulatore CGMSIM è fermo finché non sostituisci il sensore.
            </div>
          {/if}
        {:else}
          <p class="text-xs text-muted-foreground">
            Il sensore CGM ha una durata massima di <strong>10 giorni</strong>. Dopo ogni sostituzione è previsto un tempo di riscaldamento di <strong>30 minuti</strong>.
          </p>
        {/if}

        <Button
          type="button"
          variant="default"
          class="w-full font-semibold"
          disabled={savingSensor}
          onclick={() => void handleChangeSensor()}
        >
          {#if savingSensor}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Sostituzione in corso...
          {:else}
            <RefreshCw class="mr-2 h-4 w-4" />
            Cambia Sensore (Reset 10 giorni)
          {/if}
        </Button>
      </div>
    </div>

    <Dialog.Footer class="px-5 py-3.5 border-t bg-muted/30 flex justify-end">
      <Button
        type="button"
        variant="outline"
        disabled={savingSensor}
        onclick={() => (open = false)}
      >
        Chiudi
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
