using Application.FiscalEstimates;
using Shouldly;
using Xunit;

namespace UnitTests.FiscalEstimates;

/// <summary>
/// Testele obligatorii din SPEC_TAXE_ESTIMATE_PFA §12. Presupuneri: acoperire completă, fără alte
/// venituri, pierderi, contribuții voluntare sau plăți anterioare, dacă nu e spus altfel.
/// </summary>
public sealed class TaxEngine2026Tests
{
    private static readonly TaxYearParameters P2026 = new TaxYearParametersProvider().For(2026)!;
    private static readonly TaxEngine2026 Engine = new();

    private static TaxInput Input(decimal net, ProfileFlags? flags = null, decimal payments = 0, decimal? reserve = null, int weeksLeft = 10) =>
        new(new IncomeProjection(net, null, [], net, 1000, 8, weeksLeft), flags ?? new ProfileFlags(), payments, reserve, weeksLeft);

    private static TaxResult Run(decimal net, ProfileFlags? flags = null, decimal payments = 0, decimal? reserve = null) =>
        Engine.Calculate(Input(net, flags, payments, reserve), P2026);

    private static ComponentResult C(TaxResult r, string component) => r.Components.Single(c => c.Component == component);

    [Fact]
    public void Parametrii_2026_vin_din_configuratie()
    {
        P2026.RuleVersion.ShouldBe("2026.1");
        P2026.CassMinThreshold.ShouldBe(24_300);
        P2026.CasThreshold12.ShouldBe(48_600);
        P2026.CasThreshold24.ShouldBe(97_200);
        P2026.CassMaxBase.ShouldBe(291_600);
    }

    // ── §12.1 Scenarii de referință ─────────────────────────────────────────

    public static TheoryData<string, decimal, decimal, decimal, decimal, decimal> Reference => new()
    {
        { "A", 20_000, 0, 2_430, 1_800, 4_230 },
        { "B", 20_000, 0, 2_000, 1_800, 3_800 },
        { "C", 60_000, 12_150, 6_000, 4_185, 22_335 },
        { "D", 60_000, 0, 6_000, 5_400, 11_400 },
        { "E", 100_000, 24_300, 10_000, 6_570, 40_870 },
        { "F", 0, 0, 0, 0, 0 },
    };

    [Theory]
    [MemberData(nameof(Reference))]
    public void Scenarii_de_referinta(string scenario, decimal net, decimal cas, decimal cass, decimal tax, decimal total)
    {
        ProfileFlags flags = scenario switch
        {
            "B" => new ProfileFlags { EmployedFullTime = true },
            "D" => new ProfileFlags { Pensioner = true },
            _ => new ProfileFlags(),
        };

        TaxResult r = Run(net, flags);

        C(r, TaxComponents.Cas).Amount.ShouldBe(cas);
        C(r, TaxComponents.Cass).Amount.ShouldBe(cass);
        C(r, TaxComponents.IncomeTax).Amount.ShouldBe(tax);
        r.Reserve.AnnualEstimated.ShouldBe(total);
        r.Reserve.Status.ShouldBe(TaxStatuses.Estimated);
    }

    // ── §12.2 Praguri ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(24_299, 0, 2_430, 2_187, 4_617, "minimum")]
    [InlineData(24_300, 0, 2_430, 2_187, 4_617, "rate")]
    [InlineData(48_599, 0, 4_860, 4_374, 9_234, "rate")]
    [InlineData(48_600, 12_150, 4_860, 3_159, 20_169, "rate")]
    [InlineData(97_199, 12_150, 9_720, 7_533, 29_403, "rate")]
    [InlineData(97_200, 24_300, 9_720, 6_318, 40_338, "rate")]
    [InlineData(291_600, 24_300, 29_160, 23_814, 77_274, "rate")]
    [InlineData(291_601, 24_300, 29_160, 23_814, 77_274, "rate")]
    [InlineData(300_000, 24_300, 29_160, 24_654, 78_114, "rate")]
    public void Praguri(double net, double cas, double cass, double tax, double total, string cassBranch)
    {
        TaxResult r = Run((decimal)net);

        C(r, TaxComponents.Cas).Amount.ShouldBe((decimal)cas);
        C(r, TaxComponents.Cass).Amount.ShouldBe((decimal)cass);
        C(r, TaxComponents.IncomeTax).Amount.ShouldBe((decimal)tax);
        r.Reserve.AnnualEstimated.ShouldBe((decimal)total);
        // La 24.299 și 24.300 suma e aceeași; contează ramura din care vine.
        C(r, TaxComponents.Cass).Breakdown["branch"].ShouldBe(cassBranch);
    }

    // ── §12.3 Situațiile din profil ─────────────────────────────────────────

    /// <summary>Codul fiscal art. 150 alin. (1): pensionarul nu datorează CAS, oricât ar câștiga.</summary>
    [Fact]
    public void Pensionarul_nu_plateste_CAS_dar_plateste_CASS_fara_minim()
    {
        TaxResult high = Run(60_000, new ProfileFlags { Pensioner = true });
        C(high, TaxComponents.Cas).Amount.ShouldBe(0);
        C(high, TaxComponents.Cass).Amount.ShouldBe(6_000);

        TaxResult low = Run(10_000, new ProfileFlags { Pensioner = true });
        C(low, TaxComponents.Cass).Amount.ShouldBe(1_000);
        C(low, TaxComponents.Cass).Breakdown["exception"].ShouldBe("pensioner");
    }

    /// <summary>
    /// Art. 154 alin. (1) lit. a): studentul cu venituri din activități independente datorează CASS
    /// pentru ele. Scapă doar de completarea până la 6 salarii (art. 174 alin. (8) lit. a)).
    /// </summary>
    [Fact]
    public void Studentul_plateste_CASS_din_profit_fara_minim_si_CAS_ca_oricine()
    {
        TaxResult low = Run(10_000, new ProfileFlags { Student = true });
        C(low, TaxComponents.Cass).Amount.ShouldBe(1_000);
        C(low, TaxComponents.Cas).Amount.ShouldBe(0);

        C(Run(60_000, new ProfileFlags { Student = true }), TaxComponents.Cas).Amount.ShouldBe(12_150);
    }

    /// <summary>
    /// Art. 174 alin. (7) lit. a): angajatul nu completează CASS la minim. Art. 150 alin. (2) îl scutește
    /// de CAS doar pentru drepturile de autor, deci pe PFA plătește CAS peste 12 salarii.
    /// </summary>
    [Fact]
    public void Angajatul_plateste_CAS_peste_prag_si_CASS_fara_minim()
    {
        C(Run(10_000, new ProfileFlags { EmployedFullTime = true }), TaxComponents.Cass).Amount.ShouldBe(1_000);
        C(Run(60_000, new ProfileFlags { EmployedFullTime = true }), TaxComponents.Cas).Amount.ShouldBe(12_150);
    }

    [Fact]
    public void Pensionar_si_angajat_exceptiile_se_cumuleaza()
    {
        TaxResult r = Run(20_000, new ProfileFlags { Pensioner = true, EmployedFullTime = true });
        C(r, TaxComponents.Cas).Amount.ShouldBe(0);
        C(r, TaxComponents.Cass).Amount.ShouldBe(2_000);
    }

    [Fact]
    public void Fara_nicio_situatie_sub_prag_plateste_CASS_minim()
    {
        TaxResult r = Run(20_000, new ProfileFlags());
        C(r, TaxComponents.Cass).Amount.ShouldBe(2_430);
    }

    /// <summary>
    /// Ianuarie–august lipsesc: nu primesc venituri inventate din media lui septembrie. Extrapolate,
    /// câteva săptămâni dintr-un PFA intrat în noiembrie dădeau un an de zece ori mai mare decât
    /// încasările reale. Intră doar ce s-a încasat și restul anului, din media săptămânală.
    /// </summary>
    [Fact]
    public void Gol_in_acoperire_nu_primeste_venit_estimat()
    {
        IncomeProjection projection = IncomeProjector.Project(new FinancialSnapshot(
            Guid.NewGuid(),
            new DateOnly(2026, 10, 15),
            2026,
            new DateOnly(2026, 1, 1),
            new DateOnly(2026, 9, 1),
            Months(9, 10, income: 8_000),
            0));

        decimal weekly = 8_000m / 30 * 7;
        decimal weeksRemaining = (new DateOnly(2026, 12, 31).DayNumber - new DateOnly(2026, 10, 15).DayNumber) / 7m;
        projection.UncoveredPeriod.ShouldBe("01.01.2026 – 31.08.2026");
        projection.NetAnnualEstimated.ShouldBe(Math.Round(16_000 + weekly * weeksRemaining, 2));

        TaxResult r = Engine.Calculate(new TaxInput(projection, new ProfileFlags(), 0, null, 11), P2026);

        r.Components.Take(3).ShouldAllBe(c => c.Status == TaxStatuses.Estimated);
        r.Warnings.ShouldContain(TaxWarnings.CoverageGap);
        r.Reserve.Status.ShouldBe(TaxStatuses.Estimated);
    }

    /// <summary>PFA intrat în noiembrie, 2.814,80 lei încasați: anul nu trece de ce a câștigat plus restul anului.</summary>
    [Fact]
    public void PFA_intrat_in_noiembrie_nu_primeste_zece_luni_inventate()
    {
        IncomeProjection projection = IncomeProjector.Project(new FinancialSnapshot(
            Guid.NewGuid(),
            new DateOnly(2026, 11, 29),
            2026,
            new DateOnly(2026, 1, 1),
            new DateOnly(2026, 11, 1),
            [new MonthFigures(11, 2_814.80m, 0, 2_814.80m)],
            0));

        decimal weekly = 2_814.80m / 29 * 7;
        decimal weeksRemaining = (new DateOnly(2026, 12, 31).DayNumber - new DateOnly(2026, 11, 29).DayNumber) / 7m;
        projection.NetAnnualEstimated.ShouldBe(Math.Round(2_814.80m + weekly * weeksRemaining, 2));
        // ~5.900 lei: ce a încasat plus cele 4,6 săptămâni rămase. Înainte ieșea ~35.400.
        projection.NetAnnualEstimated!.Value.ShouldBeLessThan(6_000);
    }

    [Fact]
    public void PFA_infiintat_in_septembrie_proiecteaza_fara_proratare()
    {
        // Înființat 01.09, septembrie cu ~1.000 lei net pe săptămână.
        decimal september = 1_000m / 7 * 30;
        IncomeProjection projection = IncomeProjector.Project(new FinancialSnapshot(
            Guid.NewGuid(),
            new DateOnly(2026, 10, 6),
            2026,
            new DateOnly(2026, 9, 1),
            new DateOnly(2026, 9, 1),
            [new MonthFigures(9, september, 0), new MonthFigures(10, 700, 0)],
            0));

        decimal weeksRemaining = (new DateOnly(2026, 12, 31).DayNumber - new DateOnly(2026, 10, 6).DayNumber) / 7m;
        projection.WeeklyAverage.ShouldBe(1_000);
        projection.NetAnnualEstimated.ShouldBe(Math.Round(september + 700 + 1_000 * weeksRemaining, 2));

        // Plafoanele nu se proratează: sub 24.300 anual rămâne CASS minim întreg.
        TaxResult r = Engine.Calculate(new TaxInput(projection, new ProfileFlags(), 0, null, 13), P2026);
        C(r, TaxComponents.Cass).Amount.ShouldBe(2_430);
    }

    [Fact]
    public void Sub_o_saptamana_de_istoric()
    {
        IncomeProjection projection = IncomeProjector.Project(new FinancialSnapshot(
            Guid.NewGuid(),
            new DateOnly(2026, 10, 2),
            2026,
            new DateOnly(2026, 9, 28),
            new DateOnly(2026, 9, 28),
            [new MonthFigures(9, 600, 0)],
            0));

        projection.UnavailableReason.ShouldBe(TaxReasons.ShortHistory);
        Engine.Calculate(new TaxInput(projection, new ProfileFlags(), 0, null, 13), P2026)
            .Components[0].ReasonCode.ShouldBe(TaxReasons.ShortHistory);
    }

    [Fact]
    public void Doua_saptamani_din_luna_curenta_ajung_pentru_estimare()
    {
        // Intrat pe 1 noiembrie, 14 zile de încasări: estimăm din ele, fără să așteptăm o lună.
        IncomeProjection projection = IncomeProjector.Project(new FinancialSnapshot(
            Guid.NewGuid(),
            new DateOnly(2026, 11, 14),
            2026,
            new DateOnly(2026, 11, 1),
            new DateOnly(2026, 11, 1),
            [new MonthFigures(11, 2_800, 0)],
            0));

        projection.UnavailableReason.ShouldBeNull();
        projection.WeeklyAverage.ShouldBe(1_400);
        projection.WeeksUsed.ShouldBe(2);
    }

    [Fact]
    public void Venit_zero_cu_acoperire_e_zero_fara_import_e_date_insuficiente()
    {
        TaxResult zero = Run(0);
        zero.Components.Take(3).ShouldAllBe(c => c.Status == TaxStatuses.Estimated && c.Amount == 0);

        IncomeProjection none = IncomeProjector.Project(new FinancialSnapshot(
            Guid.NewGuid(), new DateOnly(2026, 6, 1), 2026, new DateOnly(2026, 1, 1), null, [], 0));
        Engine.Calculate(new TaxInput(none, new ProfileFlags(), 0, null, 30), P2026)
            .Components[0].Status.ShouldBe(TaxStatuses.InsufficientData);
    }

    [Fact]
    public void Platile_si_rezerva_existenta_scad_din_ce_e_de_pus_deoparte()
    {
        TaxResult r = Run(20_000, payments: 1_000, reserve: 500);
        r.Reserve.AnnualEstimated.ShouldBe(4_230);
        r.Reserve.Total.ShouldBe(2_730);
        r.Reserve.Weekly.ShouldBe(273);
        r.Reserve.ExistingReserveAssumedZero.ShouldBeFalse();
    }

    [Fact]
    public void An_fara_parametri()
    {
        TaxResult r = Engine.Calculate(Input(20_000), new TaxYearParametersProvider().For(2027));
        r.Components.Take(3).ShouldAllBe(c => c.Status == TaxStatuses.RuleUnavailable && c.Amount == null);
        r.Reserve.Status.ShouldBe(TaxStatuses.RuleUnavailable);
    }

    /// <summary>
    /// TVA intracomunitar = comisionul platformelor (25% din încasări) × 21%. Pe 20.000 lei din
    /// platforme: comision 5.000, TVA 1.050, adăugat la suma de pus deoparte.
    /// </summary>
    [Fact]
    public void TVA_intracomunitar_e_21_la_suta_din_comisionul_de_25_la_suta()
    {
        var projection = new IncomeProjection(20_000, null, [], 20_000, 1000, 8, 10, CommissionAnnualEstimated: 5_000);
        TaxResult r = Engine.Calculate(new TaxInput(projection, new ProfileFlags(), 0, null, 10), P2026);

        ComponentResult platform = C(r, TaxComponents.PlatformTaxes);
        platform.Status.ShouldBe(TaxStatuses.Estimated);
        platform.Amount.ShouldBe(1_050);
        platform.Breakdown["commission"].ShouldBe(5_000m);
        r.Reserve.AnnualEstimated.ShouldBe(4_230 + 1_050);
    }

    /// <summary>Impozitul nerezidenților: 2% din comisionul Bolt, adăugat la suma de pus deoparte.</summary>
    [Fact]
    public void Impozitul_nerezidentilor_e_2_la_suta_din_comisionul_Bolt()
    {
        var projection = new IncomeProjection(20_000, null, [], 20_000, 1000, 8, 10, CommissionAnnualEstimated: 5_000, BoltCommissionAnnualEstimated: 3_000);
        TaxResult r = Engine.Calculate(new TaxInput(projection, new ProfileFlags(), 0, null, 10), P2026);

        ComponentResult nonResident = C(r, TaxComponents.NonResidentTax);
        nonResident.Status.ShouldBe(TaxStatuses.Estimated);
        nonResident.Amount.ShouldBe(60);
        r.Reserve.AnnualEstimated.ShouldBe(4_230 + 1_050 + 60);
    }

    [Fact]
    public void TVA_platit_se_scade_din_ce_e_de_pus_deoparte()
    {
        var projection = new IncomeProjection(20_000, null, [], 20_000, 1000, 8, 10, CommissionAnnualEstimated: 5_000);
        TaxResult r = Engine.Calculate(new TaxInput(projection, new ProfileFlags(), 0, null, 10, 0.21m, 300), P2026);

        r.Reserve.Total.ShouldBe(4_230 + 1_050 - 300);
    }

    [Fact]
    public void Fara_incasari_din_platforme_TVA_e_zero()
    {
        TaxResult r = Run(20_000);
        C(r, TaxComponents.PlatformTaxes).Amount.ShouldBe(0);
        r.Reserve.AnnualEstimated.ShouldBe(4_230);
    }

    [Fact]
    public void Proiectia_estimeaza_si_incasarile_din_platforme_pe_an()
    {
        IncomeProjection projection = IncomeProjector.Project(new FinancialSnapshot(
            Guid.NewGuid(),
            new DateOnly(2026, 11, 14),
            2026,
            new DateOnly(2026, 11, 1),
            new DateOnly(2026, 11, 1),
            [new MonthFigures(11, 2_800, 0, 2_800)],
            0));

        decimal weeksRemaining = (new DateOnly(2026, 12, 31).DayNumber - new DateOnly(2026, 11, 14).DayNumber) / 7m;
        projection.CommissionAnnualEstimated.ShouldBe(Math.Round(2_800 + 1_400 * weeksRemaining, 2));
    }

    [Fact]
    public void Corectura_deschisa_opreste_calculul()
    {
        TaxResult r = Run(20_000, new ProfileFlags { PendingCorrection = true });
        r.Components.Take(3).ShouldAllBe(c => c.ReasonCode == TaxReasons.DataCorrectionPending && c.Amount == null);
    }

    [Theory]
    [InlineData(44_000, true)]
    [InlineData(40_000, false)]
    [InlineData(90_000, true)]
    public void Avertisment_aproape_de_plafonul_CAS(double net, bool near)
    {
        Run((decimal)net).Warnings.Contains(TaxWarnings.CasThresholdNear).ShouldBe(near);
    }

    /// <summary>Pierderea din istoricul D212 (motorul anual), fără sumă: de clarificat.</summary>
    [Fact]
    public void Pierderi_fara_suma_cer_clarificare_la_impozit() =>
        C(Run(60_000, new ProfileFlags { CarriedLosses = true }), TaxComponents.IncomeTax).ReasonCode.ShouldBe(TaxReasons.CarriedLosses);

    [Theory]
    [InlineData(5_000, 1_300)]
    [InlineData(30_000, 400)]
    public void Pierderile_reportate_scad_din_baza_impozitului_in_limita_a_70_la_suta(int losses, int tax)
    {
        // Net 20.000: CAS 0, CASS deductibilă 2.000; pierderea acoperă cel mult 14.000.
        C(Run(20_000, new ProfileFlags { CarriedLosses = true, CarriedLossesAmount = losses }), TaxComponents.IncomeTax)
            .Amount.ShouldBe(tax);
    }

    /// <summary>
    /// QA 12: toate cifrele cardului vin din același calcul — totalul anual e suma componentelor, suma de pus
    /// deoparte e totalul minus plățile, iar netul realizat nu depășește venitul brut realizat.
    /// </summary>
    [Theory]
    [InlineData(58_714, 0)]
    [InlineData(58_714, 5_932.11)]
    [InlineData(20_000, 1_000)]
    public void QA12_TheTotalIsTheSumOfTheComponentsAndNetIsAtMostGross(decimal net, decimal payments)
    {
        TaxResult r = Run(net, payments: payments);
        decimal components = new[] { TaxComponents.Cas, TaxComponents.Cass, TaxComponents.IncomeTax }.Sum(c => C(r, c).Amount ?? 0);
        r.Reserve.AnnualEstimated.ShouldBe(components);
        r.Reserve.Total.ShouldBe(Math.Max(0, components - payments));

        var snapshot = new FinancialSnapshot(Guid.NewGuid(), new DateOnly(2026, 9, 30), 2026, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 1),
            [new MonthFigures(7, 7_859.78m, 500m), new MonthFigures(8, 6_000m, -900m), new MonthFigures(9, 5_000m, 0m)], 0);
        IncomeProjection projection = IncomeProjector.Project(snapshot);
        projection.NetRealized.ShouldBeLessThanOrEqualTo(snapshot.GrossIncomeYtd);
        projection.NetRealized.ShouldBe(18_859.78m - 500m);
    }

    private static List<MonthFigures> Months(int from, int to, decimal income) =>
        Enumerable.Range(from, to - from + 1).Select(m => new MonthFigures(m, income, 0)).ToList();
}
