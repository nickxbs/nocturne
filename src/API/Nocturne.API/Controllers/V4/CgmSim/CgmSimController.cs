using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.CgmSim;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Controllers.V4.CgmSim;

[ApiController]
[Authorize]
[Route("api/v4/cgmsim")]
[Tags("CgmSim")]
public class CgmSimController : ControllerBase, IWriteScopedController
{
    public string WriteScope => Scope.TherapyReadWrite;

    private readonly INocturneDbContextFactory _contextFactory;
    private readonly IEntryService _entryService;
    private readonly IIobCalculator _iobCalculator;
    private readonly ICobCalculator _cobCalculator;
    private readonly IBolusRepository _bolusRepository;
    private readonly ITempBasalRepository _tempBasalRepository;
    private readonly ICarbIntakeRepository _carbIntakeRepository;
    private readonly IDeviceEventRepository _deviceEventRepository;
    private readonly ITargetRangeResolver _targetRangeResolver;
    private readonly ISensitivityResolver _sensitivityResolver;
    private readonly ICarbRatioResolver _carbRatioResolver;
    private readonly IPatientRecordRepository _patientRecordRepository;
    private readonly IBodyWeightService _bodyWeightService;
    private readonly IPumpSnapshotRepository? _pumpSnapshotRepository;
    private readonly IHandEnteredProfiles? _handEnteredProfiles;

    public CgmSimController(
        INocturneDbContextFactory contextFactory,
        IEntryService entryService,
        IIobCalculator iobCalculator,
        ICobCalculator cobCalculator,
        IBolusRepository bolusRepository,
        ITempBasalRepository tempBasalRepository,
        ICarbIntakeRepository carbIntakeRepository,
        IDeviceEventRepository deviceEventRepository,
        ITargetRangeResolver targetRangeResolver,
        ISensitivityResolver sensitivityResolver,
        ICarbRatioResolver carbRatioResolver,
        IPatientRecordRepository patientRecordRepository,
        IBodyWeightService bodyWeightService,
        IPumpSnapshotRepository? pumpSnapshotRepository = null,
        IHandEnteredProfiles? handEnteredProfiles = null)
    {
        _contextFactory = contextFactory;
        _entryService = entryService;
        _iobCalculator = iobCalculator;
        _cobCalculator = cobCalculator;
        _bolusRepository = bolusRepository;
        _tempBasalRepository = tempBasalRepository;
        _carbIntakeRepository = carbIntakeRepository;
        _deviceEventRepository = deviceEventRepository;
        _targetRangeResolver = targetRangeResolver;
        _sensitivityResolver = sensitivityResolver;
        _carbRatioResolver = carbRatioResolver;
        _patientRecordRepository = patientRecordRepository;
        _bodyWeightService = bodyWeightService;
        _pumpSnapshotRepository = pumpSnapshotRepository;
        _handEnteredProfiles = handEnteredProfiles;
    }

    [HttpGet("subject")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(CgmSimSubject), StatusCodes.Status200OK)]
    public async Task<ActionResult<CgmSimSubject>> GetSubject(CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);
        var entity = await GetOrCreateSettingsAsync(db, ct);
        var subject = await ResolveEffectiveSubjectAsync(entity, ct);

        return Ok(subject);
    }

    [HttpPut("subject")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetSubject", "GetSettings"])]
    [ProducesResponseType(typeof(CgmSimSubject), StatusCodes.Status200OK)]
    public async Task<ActionResult<CgmSimSubject>> UpdateSubject(
        [FromBody] CgmSimSubject model,
        CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);
        var entity = await GetOrCreateSettingsAsync(db, ct);

        // Update PatientRecord if age or sex specified
        var patient = await _patientRecordRepository.GetOrCreateAsync(ct);
        if (model.Age > 0)
        {
            var birthYear = DateTime.UtcNow.Year - model.Age;
            patient.DateOfBirth = new DateOnly(birthYear, 1, 1);
        }

        if (string.Equals(model.Sex, "female", StringComparison.OrdinalIgnoreCase))
        {
            patient.Sex = Nocturne.Core.Models.V4.BiologicalSex.Female;
        }
        else if (string.Equals(model.Sex, "male", StringComparison.OrdinalIgnoreCase))
        {
            patient.Sex = Nocturne.Core.Models.V4.BiologicalSex.Male;
        }

        await _patientRecordRepository.UpdateAsync(patient, Nocturne.Core.Contracts.V4.WriteOrigin.Live, ct);

        // Update BodyWeight if weight specified
        if (model.Weight > 0)
        {
            await _bodyWeightService.CreateBodyWeightsAsync(new[]
            {
                new Nocturne.Core.Models.BodyWeight
                {
                    WeightKg = (decimal)model.Weight,
                    Mills = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    CreatedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    EnteredBy = "cgmsim",
                }
            }, Nocturne.Core.Contracts.V4.WriteOrigin.Live, ct);
        }

        // Entity fallback storage
        entity.Sex = model.Sex;
        entity.Weight = model.Weight;
        if (model.Height > 0) entity.Height = model.Height;
        entity.Age = model.Age;
        if (!string.IsNullOrWhiteSpace(model.ActivityLevel))
        {
            entity.ActivityLevel = model.ActivityLevel.Trim().ToLowerInvariant();
        }

        await db.SaveChangesAsync(ct);

        var subject = await ResolveEffectiveSubjectAsync(entity, ct);
        return Ok(subject);
    }

    [HttpGet("parameters")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(CgmSimParameters), StatusCodes.Status200OK)]
    public async Task<ActionResult<CgmSimParameters>> GetParameters(CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);
        var entity = await GetOrCreateSettingsAsync(db, ct);

        return Ok(new CgmSimParameters
        {
            Isf = entity.Isf > 0 ? entity.Isf : 50.0,
            Dia = entity.Dia > 0 ? entity.Dia : 6.0,
            CarbsAbsTime = entity.CarbsAbsTime > 0 ? entity.CarbsAbsTime : 360,
            InsulinPeak = entity.InsulinPeak > 0 ? entity.InsulinPeak : 75,
            Cr = entity.Cr > 0 ? entity.Cr : 10.0,
        });
    }

    [HttpPut("parameters")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetParameters", "GetSettings"])]
    [ProducesResponseType(typeof(CgmSimParameters), StatusCodes.Status200OK)]
    public async Task<ActionResult<CgmSimParameters>> UpdateParameters(
        [FromBody] CgmSimParameters model,
        CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);
        var entity = await GetOrCreateSettingsAsync(db, ct);

        // Simulator-specific kinetics and parameters
        entity.CarbsAbsTime = model.CarbsAbsTime;
        entity.InsulinPeak = model.InsulinPeak;
        if (model.Isf > 0) entity.Isf = model.Isf;
        if (model.Dia > 0) entity.Dia = model.Dia;
        if (model.Cr > 0) entity.Cr = model.Cr;

        await db.SaveChangesAsync(ct);

        return Ok(new CgmSimParameters
        {
            Isf = entity.Isf,
            Dia = entity.Dia,
            CarbsAbsTime = entity.CarbsAbsTime,
            InsulinPeak = entity.InsulinPeak,
            Cr = entity.Cr,
        });
    }

    [HttpGet("settings")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(CgmSimSettings), StatusCodes.Status200OK)]
    public async Task<ActionResult<CgmSimSettings>> GetSettings(CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);
        var entity = await GetOrCreateSettingsAsync(db, ct);

        var subject = await ResolveEffectiveSubjectAsync(entity, ct);

        return Ok(new CgmSimSettings
        {
            Subject = subject,
            Parameters = new CgmSimParameters
            {
                Isf = entity.Isf > 0 ? entity.Isf : 50.0,
                Dia = entity.Dia > 0 ? entity.Dia : 6.0,
                CarbsAbsTime = entity.CarbsAbsTime > 0 ? entity.CarbsAbsTime : 360,
                InsulinPeak = entity.InsulinPeak > 0 ? entity.InsulinPeak : 75,
                Cr = entity.Cr > 0 ? entity.Cr : 10.0,
            },
            IsInitialized = entity.IsInitialized,
            UpdatedAt = entity.UpdatedAt,
        });
    }

    [HttpPost("initialize")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetSettings", "GetSubject", "GetParameters"])]
    [ProducesResponseType(typeof(CgmSimSettings), StatusCodes.Status200OK)]
    public async Task<ActionResult<CgmSimSettings>> Initialize(
        [FromBody] CgmSimInitializeRequest request,
        CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);
        var entity = await GetOrCreateSettingsAsync(db, ct);

        // Update PatientRecord
        var patient = await _patientRecordRepository.GetOrCreateAsync(ct);
        if (request.Subject.Age > 0)
        {
            var birthYear = DateTime.UtcNow.Year - request.Subject.Age;
            patient.DateOfBirth = new DateOnly(birthYear, 1, 1);
        }

        if (string.Equals(request.Subject.Sex, "female", StringComparison.OrdinalIgnoreCase))
        {
            patient.Sex = Nocturne.Core.Models.V4.BiologicalSex.Female;
        }
        else if (string.Equals(request.Subject.Sex, "male", StringComparison.OrdinalIgnoreCase))
        {
            patient.Sex = Nocturne.Core.Models.V4.BiologicalSex.Male;
        }

        await _patientRecordRepository.UpdateAsync(patient, Nocturne.Core.Contracts.V4.WriteOrigin.Live, ct);

        // Update BodyWeight
        if (request.Subject.Weight > 0)
        {
            await _bodyWeightService.CreateBodyWeightsAsync(new[]
            {
                new Nocturne.Core.Models.BodyWeight
                {
                    WeightKg = (decimal)request.Subject.Weight,
                    Mills = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    CreatedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    EnteredBy = "cgmsim-init",
                }
            }, Nocturne.Core.Contracts.V4.WriteOrigin.Live, ct);
        }

        entity.Sex = request.Subject.Sex;
        entity.Weight = request.Subject.Weight;
        entity.Height = request.Subject.Height > 0 ? request.Subject.Height : 170.0;
        entity.Age = request.Subject.Age;
        entity.ActivityLevel = !string.IsNullOrWhiteSpace(request.Subject.ActivityLevel)
            ? request.Subject.ActivityLevel.Trim().ToLowerInvariant()
            : "moderate";

        var calculated = CalculateParametersFromSubject(request.Subject);
        var parameters = request.Parameters;

        entity.Isf = parameters is { Isf: > 0 } ? parameters.Isf : calculated.Isf;
        entity.Dia = parameters is { Dia: > 0 } ? parameters.Dia : calculated.Dia;
        entity.CarbsAbsTime = parameters is { CarbsAbsTime: > 0 } ? parameters.CarbsAbsTime : calculated.CarbsAbsTime;
        entity.InsulinPeak = parameters is { InsulinPeak: > 0 } ? parameters.InsulinPeak : calculated.InsulinPeak;
        entity.Cr = parameters is { Cr: > 0 } ? parameters.Cr : calculated.Cr;

        entity.IsInitialized = true;

        await db.SaveChangesAsync(ct);

        // Seed a hand-entered Default profile when the tenant has none yet so all subsequent
        // UI edits flow through ProfileController.EditProfile without 409 origin refusals.
        if (_handEnteredProfiles is not null && !await db.TherapySettings.AnyAsync(ct))
        {
            var initialSchedules = new ProfileSchedules(
                Basal: null,
                CarbRatio:
                [
                    new Nocturne.Core.Models.V4.ScheduleEntry
                    {
                        Time = "00:00",
                        TimeAsSeconds = 0,
                        Value = entity.Cr,
                    }
                ],
                Sensitivity:
                [
                    new Nocturne.Core.Models.V4.ScheduleEntry
                    {
                        Time = "00:00",
                        TimeAsSeconds = 0,
                        Value = entity.Isf,
                    }
                ],
                TargetRange:
                [
                    new Nocturne.Core.Models.V4.TargetRangeEntry
                    {
                        Time = "00:00",
                        TimeAsSeconds = 0,
                        Low = 70.0,
                        High = 180.0,
                    }
                ]);

            try
            {
                await _handEnteredProfiles.EnterFirstAsync(initialSchedules, patient.Timezone, ct);
            }
            catch (ConflictRefusedException)
            {
                // Another request created the tenant's first profile concurrently.
            }
        }

        var subject = await ResolveEffectiveSubjectAsync(entity, ct);

        return Ok(new CgmSimSettings
        {
            Subject = subject,
            Parameters = new CgmSimParameters
            {
                Isf = entity.Isf,
                Dia = entity.Dia,
                CarbsAbsTime = entity.CarbsAbsTime,
                InsulinPeak = entity.InsulinPeak,
                Cr = entity.Cr,
            },
            IsInitialized = entity.IsInitialized,
            UpdatedAt = entity.UpdatedAt,
        });
    }

    internal static CgmSimParameters CalculateParametersFromSubject(CgmSimSubject subject)
    {
        var weight = subject.Weight > 0 ? subject.Weight : 70.0;
        var heightM = (subject.Height > 0 ? subject.Height : 170.0) / 100.0;
        var bmi = heightM > 0 ? weight / (heightM * heightM) : 22.0;

        var activityFactor = subject.ActivityLevel?.Trim().ToLowerInvariant() switch
        {
            "sedentary" => 0.65,
            "active" => 0.48,
            "athlete" => 0.40,
            _ => 0.55, // moderate
        };

        var sexFactor = subject.Sex?.Trim().ToLowerInvariant() switch
        {
            "female" => 0.96,
            "male" => 1.0,
            _ => 0.98,
        };

        var ageFactor = subject.Age switch
        {
            < 18 => 1.05,
            > 65 => 0.92,
            _ => 1.0,
        };

        var bmiFactor = bmi switch
        {
            > 30 => 1.15,
            > 25 => 1.07,
            < 18.5 => 0.92,
            _ => 1.0,
        };

        var tdd = Math.Max(10.0, weight * activityFactor * sexFactor * ageFactor * bmiFactor);
        var isf = Math.Round((1800.0 / tdd) * 2.0, MidpointRounding.AwayFromZero) / 2.0;
        var cr = Math.Round((500.0 / tdd) * 10.0, MidpointRounding.AwayFromZero) / 10.0;

        return new CgmSimParameters
        {
            Isf = Math.Clamp(isf, 5.0, 500.0),
            Cr = Math.Clamp(cr, 1.0, 100.0),
            Dia = 6.0,
            CarbsAbsTime = 360,
            InsulinPeak = 75,
        };
    }

    [HttpGet("wizard-preview")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(CgmSimWizardPreview), StatusCodes.Status200OK)]
    public async Task<ActionResult<CgmSimWizardPreview>> GetWizardPreview(
        [FromQuery] double carbs = 0,
        [FromQuery] double adjustment = 0,
        CancellationToken ct = default)
    {
        await using var db = await _contextFactory.CreateAsync(ct);
        var entity = await GetOrCreateSettingsAsync(db, ct);

        var nowMills = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var profileIsf = await _sensitivityResolver.FindSensitivityAsync(nowMills, null, ct);
        var profileCr = await _carbRatioResolver.GetCarbRatioAsync(nowMills, null, ct);

        var isf = profileIsf is > 0 ? profileIsf.Value : (entity.Isf > 0 ? entity.Isf : 50.0);
        var cr = profileCr is > 0 ? profileCr.Value : (entity.Cr > 0 ? entity.Cr : 10.0);
        var entries = (await _entryService.GetEntriesAsync("sgv", 1, 0, ct)).ToList();
        var currentEntry = entries.FirstOrDefault();
        double? currentBg = currentEntry is not null && (nowMills - currentEntry.Mills) <= 30 * 60 * 1000L
            ? (currentEntry.Sgv ?? currentEntry.Mgdl)
            : null;

        var targetRange = await _targetRangeResolver.FindBGTargetRangeAsync(nowMills, null, ct);
        var targetBg = targetRange is { } range ? (range.Low + range.High) / 2.0 : 100.0;
        if (targetBg <= 0)
        {
            targetBg = 100.0;
        }

        var iobFrom = DateTime.UtcNow.AddHours(-8);
        var cobFrom = DateTime.UtcNow.AddHours(-6);

        var boluses = (await _bolusRepository.GetAsync(
            from: iobFrom, to: null, device: null, source: null,
            limit: 1000, offset: 0, descending: false, ct: ct)).ToList();
        var tempBasals = (await _tempBasalRepository.GetAsync(
            from: iobFrom, to: null, device: null, source: null,
            limit: 1000, offset: 0, descending: false, ct: ct)).ToList();
        var carbIntakes = (await _carbIntakeRepository.GetAsync(
            from: cobFrom, to: null, device: null, source: null,
            limit: 1000, offset: 0, descending: false, ct: ct)).ToList();

        var iobResult = await _iobCalculator.CalculateTotalAsync(boluses, tempBasals, PumpSuspensions.None, nowMills, ct: ct);
        var cobResult = await _cobCalculator.CalculateTotalAsync(carbIntakes, boluses, tempBasals, PumpSuspensions.None, nowMills, ct: ct);

        var bgUnits = currentBg.HasValue
            ? Math.Round(((currentBg.Value - targetBg) / isf) * 10.0, MidpointRounding.AwayFromZero) / 10.0
            : 0.0;
        var choUnits = Math.Round((carbs / cr) * 10.0, MidpointRounding.AwayFromZero) / 10.0;
        var cobUnits = Math.Round(((cobResult?.Cob ?? 0.0) / cr) * 10.0, MidpointRounding.AwayFromZero) / 10.0;
        var iobUnits = Math.Round((-(iobResult.Iob ?? 0.0)) * 10.0, MidpointRounding.AwayFromZero) / 10.0;
        var adjUnits = Math.Round(adjustment * 10.0, MidpointRounding.AwayFromZero) / 10.0;

        var recommended = Math.Max(
            0.0,
            Math.Round((bgUnits + choUnits + cobUnits + iobUnits + adjUnits) * 10.0, MidpointRounding.AwayFromZero) / 10.0);

        return Ok(new CgmSimWizardPreview
        {
            Carbs = carbs,
            BgUnits = bgUnits,
            ChoUnits = choUnits,
            CobUnits = cobUnits,
            IobUnits = iobUnits,
            AdjustmentUnits = adjUnits,
            RecommendedBolus = recommended,
            CurrentBg = currentBg,
            TargetBg = targetBg,
            Isf = isf,
            Cr = cr,
        });
    }

    private async Task<CgmSimSubject> ResolveEffectiveSubjectAsync(CgmSimSettingsEntity entity, CancellationToken ct)
    {
        var patient = await _patientRecordRepository.GetAsync(ct);
        var weights = await _bodyWeightService.GetBodyWeightsAsync(count: 1, skip: 0, cancellationToken: ct);
        var latestWeight = weights.FirstOrDefault();

        var sex = patient?.Sex switch
        {
            Nocturne.Core.Models.V4.BiologicalSex.Female => "female",
            Nocturne.Core.Models.V4.BiologicalSex.Male => "male",
            _ => !string.IsNullOrEmpty(entity.Sex) ? entity.Sex : "male",
        };

        var age = 30;
        if (patient?.DateOfBirth.HasValue == true)
        {
            var dob = patient.DateOfBirth.Value;
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            age = today.Year - dob.Year;
            if (dob > today.AddYears(-age)) age--;
        }
        else if (entity.Age > 0)
        {
            age = entity.Age;
        }

        var weight = latestWeight is not null && latestWeight.WeightKg > 0
            ? (double)latestWeight.WeightKg
            : (entity.Weight > 0 ? entity.Weight : 70.0);

        return new CgmSimSubject
        {
            Sex = sex,
            Weight = weight,
            Height = entity.Height > 0 ? entity.Height : 170.0,
            Age = Math.Max(1, Math.Min(150, age)),
            ActivityLevel = !string.IsNullOrWhiteSpace(entity.ActivityLevel) ? entity.ActivityLevel : "moderate",
        };
    }

    private static async Task<CgmSimSettingsEntity> GetOrCreateSettingsAsync(
        NocturneDbContext db,
        CancellationToken ct)
    {
        var entity = await db.CgmSimSettings.FirstOrDefaultAsync(ct);
        if (entity is not null)
        {
            return entity;
        }

        entity = new CgmSimSettingsEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = db.TenantId,
        };

        db.CgmSimSettings.Add(entity);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            var existing = await db.CgmSimSettings.FirstOrDefaultAsync(ct);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }

        return entity;
    }

    [HttpGet("noise")]
    [RequireScope(Scope.TherapyRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(CgmSimNoiseData), StatusCodes.Status200OK)]
    public async Task<ActionResult<CgmSimNoiseData>> GetNoise(CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);
        var entity = await GetOrCreateSettingsAsync(db, ct);

        var points = string.IsNullOrEmpty(entity.NoisePointsJson)
            ? []
            : System.Text.Json.JsonSerializer.Deserialize<List<CgmSimNoisePoint>>(entity.NoisePointsJson) ?? [];

        return Ok(new CgmSimNoiseData
        {
            Points = points,
            GeneratedAt = entity.NoiseGeneratedAt,
        });
    }

    [HttpPut("noise")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetNoise"])]
    [ProducesResponseType(typeof(CgmSimNoiseData), StatusCodes.Status200OK)]
    public async Task<ActionResult<CgmSimNoiseData>> UpdateNoise(
        [FromBody] CgmSimNoiseData model,
        CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);
        var entity = await GetOrCreateSettingsAsync(db, ct);

        entity.NoisePointsJson = System.Text.Json.JsonSerializer.Serialize(model.Points ?? []);
        entity.NoiseGeneratedAt = model.GeneratedAt ?? DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return Ok(new CgmSimNoiseData
        {
            Points = model.Points ?? [],
            GeneratedAt = entity.NoiseGeneratedAt,
        });
    }

    [HttpPost("kickstart")]
    [RequireDeclaredWriteScope]
    [RemoteCommand]
    [ProducesResponseType(typeof(Entry[]), StatusCodes.Status200OK)]
    public async Task<ActionResult<Entry[]>> Kickstart(CancellationToken ct)
    {
        var existing = (await _entryService.GetEntriesAsync("sgv", 1, 0, ct)).ToList();
        if (existing.Count > 0)
        {
            return Ok(existing.ToArray());
        }

        var now = DateTimeOffset.UtcNow;
        var offsetsMinutes = new[] { -15, -10, -5 };
        var kickstartEntries = offsetsMinutes.Select(offset =>
        {
            var timestamp = now.AddMinutes(offset);
            var mills = timestamp.ToUnixTimeMilliseconds();
            return new Entry
            {
                Type = "sgv",
                Sgv = 100,
                Mgdl = 100,
                Direction = "Flat",
                Mills = mills,
                DateString = timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                Device = "cgmsim-node",
                App = "cgmsim",
                DataSource = "cgmsim",
            };
        }).ToArray();

        await _entryService.CreateEntriesAsync(kickstartEntries, Nocturne.Core.Contracts.V4.WriteOrigin.Live, ct);

        var latestSensor = await _deviceEventRepository.GetLatestByEventTypesAsync(
            [DeviceEventType.SensorStart, DeviceEventType.SensorChange],
            patientDeviceId: null,
            asOf: null,
            ct);
        if (latestSensor is null)
        {
            await _deviceEventRepository.CreateAsync(
                new Nocturne.Core.Models.V4.DeviceEvent
                {
                    Timestamp = now.AddMinutes(-35).UtcDateTime,
                    EventType = DeviceEventType.SensorStart,
                    Notes = "Initial CGM Sensor Start (10d)",
                    App = "cgmsim",
                    DataSource = "cgmsim",
                },
                Nocturne.Core.Contracts.V4.WriteOrigin.Live,
                ct);
        }

        if (_pumpSnapshotRepository is not null)
        {
            var latestPump = await _pumpSnapshotRepository.GetLatestAsync(null, ct);
            if (latestPump is null)
            {
                await _pumpSnapshotRepository.CreateAsync(
                    new Nocturne.Core.Models.V4.PumpSnapshot
                    {
                        Timestamp = now.AddMinutes(-35).UtcDateTime,
                        Reservoir = 200.0,
                        Device = "cgmsim-pump",
                        App = "cgmsim",
                        DataSource = "cgmsim",
                    },
                    Nocturne.Core.Contracts.V4.WriteOrigin.Live,
                    ct);
            }
        }

        return Ok(kickstartEntries);
    }
}
