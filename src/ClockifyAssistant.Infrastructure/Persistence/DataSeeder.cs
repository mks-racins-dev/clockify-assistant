using ClockifyAssistant.Application;
using ClockifyAssistant.Domain;
using Microsoft.EntityFrameworkCore;

namespace ClockifyAssistant.Infrastructure.Persistence;

/// <summary>Seeds the template catalog and aliases from the plan once (empty tables only).</summary>
public static class DataSeeder
{
    public const string Internal = "Marketing 5reasons - Internal Projects";
    public const string External = "5reasons Marketing - External projects";
    public const string MetaAds = "Meta Ads";

    public static async Task SeedAsync(IAppDbContext db, CancellationToken ct)
    {
        if (!await db.Templates.AnyAsync(ct))
        {
            var list = new List<TaskTemplate>();
            foreach (var c in new[] { "Plateform", "East101", "Polaris", "Hungry Angry", "Uniki", "Eiropas Apavi LV", "22Games" })
                list.Add(Daily(c, MetaAds, "проверка аккаунта и критических проблем", 5));
            list.Add(Daily(External, "SMM Ads Team Meet", "дейли", 20));

            list.Add(Weekly(WeekDays.Monday, "Uniki", MetaAds, "еженедельный отчет", 60));
            list.Add(Weekly(WeekDays.Tuesday, "Plateform", MetaAds, "внутренний созвон", 60, min: 60));
            list.Add(Weekly(WeekDays.Wednesday, "Hungry Angry", MetaAds, "внутренний созвон", 50));
            list.Add(Weekly(WeekDays.Wednesday, "East101", MetaAds, "внутренний созвон", 50));
            list.Add(Weekly(WeekDays.Thursday, Internal, "Process Organization", "внутренний общий созвон", 60));

            foreach (var c in new[] { "Polaris", "Eiropas Apavi LV", "22Games" })
            {
                list.Add(Extra(c, "ревизия events manager - тестирование событий", 40));
                list.Add(Extra(c, "ревизия commerce manager - проверка url, проверка изображений и др проблем", 40));
            }
            list.Add(Extra("Plateform", "проверить интеграцию лид-форм - zapier - тг бот", 25));
            var placements = Extra("*", "проверка, как объявления выглядят во всех плейсментах", 10);
            placements.TriggerKeyword = "запуск";
            list.Add(placements);
            var optimization = Extra("*", "оптимизация рекламных кампаний", 30);
            optimization.MinMinutes = 20;
            optimization.MaxMinutes = 60;
            list.Add(optimization);

            db.Templates.AddRange(list);
        }

        // Templates added after the initial seed: insert into any database that does not have them yet
        // (matched by client/project/description, so a template deactivated by the user is not re-added).
        foreach (var t in AddedTemplates())
            if (!await db.Templates.AnyAsync(x => x.ClientName == t.ClientName && x.ProjectName == t.ProjectName && x.Description == t.Description, ct))
                db.Templates.Add(t);

        // Retired templates: deactivate in databases seeded before they were removed.
        foreach (var t in await db.Templates.Where(t => t.Active && t.ClientName == Internal && t.ProjectName == "Process Organization" && t.Description == "коммуникация с командой на протяжении дня").ToListAsync(ct))
            t.Active = false;

        // Insert any built-in aliases that are missing (existing rows, including user edits, are left untouched).
        var existing = (await db.Aliases.Select(a => a.Alias).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, client) in DefaultAliases)
            if (existing.Add(alias))
                db.Aliases.Add(new ProjectAlias { Alias = alias, ClientName = client });
        await db.SaveChangesAsync(ct);
    }

    private static IEnumerable<TaskTemplate> AddedTemplates() =>
    [
        Daily(External, "Work plan and communications", "заполнение клокифай", 15),
        Daily(External, "Work plan and communications", "проверка почты и чатов", 10),
    ];

    private static readonly (string Alias, string Client)[] DefaultAliases =
    {
        ("polaris", "Polaris"), ("полярис", "Polaris"), ("полярик", "Polaris"), ("поларис", "Polaris"),

        ("plateform", "Plateform"), ("platform", "Plateform"), ("плейт", "Plateform"), ("плейформ", "Plateform"),
        ("плейтформ", "Plateform"), ("платформ", "Plateform"), ("платформа", "Plateform"), ("плато", "Plateform"),

        ("uniki", "Uniki"), ("юники", "Uniki"), ("уники", "Uniki"), ("юник", "Uniki"),

        ("hungry", "Hungry Angry"), ("hungryangry", "Hungry Angry"), ("ha", "Hungry Angry"), ("ха", "Hungry Angry"),
        ("хангри", "Hungry Angry"), ("ханри", "Hungry Angry"), ("хангриэнгри", "Hungry Angry"), ("хангри энгри", "Hungry Angry"),

        ("east", "East101"), ("east 101", "East101"), ("ист", "East101"), ("ист101", "East101"), ("ист 101", "East101"),

        ("eiropas", "Eiropas Apavi LV"), ("европас", "Eiropas Apavi LV"), ("apavi", "Eiropas Apavi LV"), ("апави", "Eiropas Apavi LV"),

        ("22games", "22Games"), ("22", "22Games"), ("22 games", "22Games"), ("22геймс", "22Games"),
        ("22 геймс", "22Games"), ("геймс", "22Games"), ("games", "22Games"),

        ("mprental", "MPRental"), ("mp rental", "MPRental"), ("mp", "MPRental"), ("мпрентал", "MPRental"),
        ("мп рентал", "MPRental"), ("мп", "MPRental"), ("рентал", "MPRental"),
    };

    private static TaskTemplate Daily(string client, string project, string desc, int minutes) => new()
    {
        Kind = TemplateKind.Daily, ClientName = client, ProjectName = project, Description = desc, DefaultMinutes = minutes, Days = WeekDays.Workdays,
    };

    private static TaskTemplate Weekly(WeekDays day, string client, string project, string desc, int minutes, int? min = null) => new()
    {
        Kind = TemplateKind.Weekly, ClientName = client, ProjectName = project, Description = desc, DefaultMinutes = minutes, Days = day, MinMinutes = min,
    };

    private static TaskTemplate Extra(string client, string desc, int minutes, int minDaysBetween = 0) => new()
    {
        Kind = TemplateKind.Additional, ClientName = client, ProjectName = MetaAds, Description = desc, DefaultMinutes = minutes,
        Days = WeekDays.Workdays, MinDaysBetween = minDaysBetween,
    };
}
