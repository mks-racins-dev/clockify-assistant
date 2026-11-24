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
            list.Add(Daily(Internal, "Process Organization", "коммуникация с командой на протяжении дня", 60));
            list.Add(Daily(External, "SMM Ads Team Meet", "дейли", 20));

            list.Add(Weekly(WeekDays.Monday, "Uniki", MetaAds, "еженедельный отчет", 60));
            list.Add(Weekly(WeekDays.Tuesday, "Plateform", MetaAds, "внутренний созвон", 60, min: 60));
            list.Add(Weekly(WeekDays.Wednesday, "Hungry Angry", MetaAds, "внутренний созвон", 50));
            list.Add(Weekly(WeekDays.Wednesday, "East101", MetaAds, "внутренний созвон", 50));
            list.Add(Weekly(WeekDays.Thursday, Internal, "Process Organization", "внутренний общий созвон", 60));

            foreach (var c in new[] { "Polaris", "Eiropas Apavi LV", "22Games" })
            {
                list.Add(Extra(c, "ревизия events manager - тестирование событий", 40, minDaysBetween: 7));
                list.Add(Extra(c, "ревизия commerce manager - проверка url, проверка изображений и др проблем", 40, minDaysBetween: 7));
            }
            list.Add(Extra("Plateform", "проверить интеграцию лид-форм - zapier - тг бот", 25, minDaysBetween: 7));
            var placements = Extra("*", "проверка, как объявления выглядят во всех плейсментах", 10);
            placements.TriggerKeyword = "запуск";
            list.Add(placements);
            var optimization = Extra("*", "оптимизация рекламных кампаний", 30);
            optimization.MinMinutes = 20;
            optimization.MaxMinutes = 60;
            list.Add(optimization);

            db.Templates.AddRange(list);
        }

        if (!await db.Aliases.AnyAsync(ct))
        {
            var aliases = new (string Alias, string Client)[]
            {
                ("полярис", "Polaris"), ("полярик", "Polaris"), ("polaris", "Polaris"),
                ("плейтформ", "Plateform"), ("платформа", "Plateform"), ("plateform", "Plateform"),
                ("юники", "Uniki"), ("уники", "Uniki"), ("uniki", "Uniki"),
                ("hungry", "Hungry Angry"), ("ханри", "Hungry Angry"), ("хангри", "Hungry Angry"),
                ("east", "East101"), ("ист", "East101"),
                ("европас", "Eiropas Apavi LV"), ("eiropas", "Eiropas Apavi LV"),
                ("22games", "22Games"), ("22 геймс", "22Games"),
            };
            db.Aliases.AddRange(aliases.Select(a => new ProjectAlias { Alias = a.Alias, ClientName = a.Client }));
        }
        await db.SaveChangesAsync(ct);
    }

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
