using System.Text.Json.Nodes;
using ClockifyAssistant.Application;
using ClockifyAssistant.Domain;
using ClockifyAssistant.Infrastructure.OpenAi;

namespace ClockifyAssistant.UnitTests;

public class WorkingCalendarTests
{
    [Theory]
    [InlineData("2026-11-23", true)]   // Monday
    [InlineData("2026-11-28", false)]  // Saturday
    [InlineData("2026-11-18", false)]  // Proclamation Day
    [InlineData("2026-04-03", false)]  // Good Friday (Easter 2026-04-05)
    [InlineData("2026-04-06", false)]  // Easter Monday
    [InlineData("2026-06-23", false)]  // Līgo
    public void Resolves_working_days_and_latvian_holidays(string date, bool working) =>
        Assert.Equal(working, WorkingCalendar.Resolve(DateOnly.Parse(date), 480, []).IsWorking);

    [Fact]
    public void Holiday_on_weekend_moves_to_monday()
    {
        // 18 Nov 2028 is Saturday → Monday 20 Nov is a holiday.
        Assert.False(WorkingCalendar.Resolve(new DateOnly(2028, 11, 20), 480, []).IsWorking);
    }

    [Fact]
    public void Vacation_exception_excludes_day_and_weekend_work_includes()
    {
        var ex = new[]
        {
            new CalendarException { Id = 1, From = new(2026, 11, 23), To = new(2026, 11, 24), Kind = DayKind.Vacation },
            new CalendarException { Id = 2, From = new(2026, 11, 28), To = new(2026, 11, 28), Kind = DayKind.WeekendWork, TargetMinutesOverride = 120 },
        };
        Assert.False(WorkingCalendar.Resolve(new(2026, 11, 24), 480, ex).IsWorking);
        var sat = WorkingCalendar.Resolve(new(2026, 11, 28), 480, ex);
        Assert.True(sat.IsWorking);
        Assert.Equal(120, sat.TargetMinutes);
    }

    [Fact]
    public void Easter_is_computed()
    {
        Assert.Equal(new DateOnly(2026, 4, 5), LatvianHolidays.EasterSunday(2026));
        Assert.Equal(new DateOnly(2027, 3, 28), LatvianHolidays.EasterSunday(2027));
    }
}

public class TimeAllocatorTests
{
    private static readonly DateTime S = new(2026, 11, 23, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Places_sequentially_and_skips_busy_intervals()
    {
        var busy = new[] { new Interval(S.AddMinutes(30), S.AddMinutes(60)) };
        var r = TimeAllocator.Allocate(S, S.AddHours(8), busy, [new(1, 20 * 60, null), new(2, 20 * 60, null)]);
        Assert.Equal(S, r[1].Start);
        Assert.Equal(S.AddMinutes(60), r[2].Start); // 20 min does not fit 08:20–08:30
        Assert.False(r[1].Overlaps(busy[0]) || r[2].Overlaps(busy[0]));
    }

    [Fact]
    public void Fixed_start_is_respected_and_others_fill_around()
    {
        var r = TimeAllocator.Allocate(S, S.AddHours(8), [], [new(1, 60 * 60, null), new(2, 20 * 60, S.AddMinutes(30))]);
        Assert.Equal(S.AddMinutes(30), r[2].Start);
        Assert.Equal(S.AddMinutes(50), r[1].Start);
    }

    [Fact]
    public void Overflow_continues_after_window_without_overlap()
    {
        var r = TimeAllocator.Allocate(S, S.AddHours(1), [], [new(1, 50 * 60, null), new(2, 30 * 60, null)]);
        Assert.Equal(S.AddMinutes(50), r[2].Start);
        Assert.True(r[2].End > S.AddHours(1));
    }
}

public class StateMachineTests
{
    [Theory]
    [InlineData(WorkDayStatus.Draft, WorkDayStatus.AwaitingApproval, true)]
    [InlineData(WorkDayStatus.Draft, WorkDayStatus.Approved, false)]
    [InlineData(WorkDayStatus.AwaitingApproval, WorkDayStatus.Approved, true)]
    [InlineData(WorkDayStatus.Syncing, WorkDayStatus.PartiallySynced, true)]
    [InlineData(WorkDayStatus.Synced, WorkDayStatus.Draft, false)]
    [InlineData(WorkDayStatus.Synced, WorkDayStatus.RevisionRequired, true)]
    public void Transitions(WorkDayStatus from, WorkDayStatus to, bool ok) => Assert.Equal(ok, WorkDayStateMachine.CanTransition(from, to));

    [Fact]
    public void Change_after_sync_requires_revision()
    {
        var d = new WorkDay { Status = WorkDayStatus.Synced };
        d.MarkChanged();
        Assert.Equal(WorkDayStatus.RevisionRequired, d.Status);
        var a = new WorkDay { Status = WorkDayStatus.AwaitingApproval };
        a.MarkChanged();
        Assert.Equal(WorkDayStatus.Draft, a.Status);
    }
}

public class ProjectMatcherTests
{
    private static readonly List<CatalogProject> Projects =
    [
        new() { Id = 1, Name = "Meta Ads", ClientName = "Polaris" },
        new() { Id = 2, Name = "Google Ads", ClientName = "Polaris" },
        new() { Id = 3, Name = "Meta Ads", ClientName = "Uniki" },
        new() { Id = 4, Name = "Process Organization", ClientName = "Marketing 5reasons - Internal Projects" },
        new() { Id = 5, Name = "Old", ClientName = "Uniki", Archived = true },
    ];
    private static readonly List<ProjectAlias> Aliases = [new() { Alias = "полярис", ClientName = "Polaris" }, new() { Alias = "юники", ClientName = "Uniki" }];

    [Fact]
    public void Alias_and_default_project()
    {
        var r = ProjectMatcher.Resolve("полярис", null, Projects, Aliases, "Meta Ads");
        Assert.Equal(1, r.Project?.Id);
    }

    [Fact]
    public void Inflected_alias_matches_by_prefix() =>
        Assert.Equal("Uniki", ProjectMatcher.ResolveClient("юникам", Aliases, ["Polaris", "Uniki"]));

    [Fact]
    public void Explicit_project_wins() => Assert.Equal(2, ProjectMatcher.Resolve("Polaris", "google", Projects, Aliases, "Meta Ads").Project?.Id);

    [Fact]
    public void Unknown_client_never_guesses()
    {
        var r = ProjectMatcher.Resolve("Зебра", null, Projects, Aliases, "Meta Ads");
        Assert.Null(r.Project);
        Assert.NotNull(r.Problem);
    }

    [Fact]
    public void Ambiguous_without_default_asks()
    {
        var r = ProjectMatcher.Resolve("Polaris", null, Projects, Aliases, "Nope");
        Assert.Null(r.Project);
        Assert.Equal(2, r.Candidates.Count);
    }

    [Fact]
    public void Archived_projects_are_ignored() => Assert.Equal(3, ProjectMatcher.Resolve("Uniki", null, Projects, Aliases, "x").Project?.Id);
}

public class TextAndParsingTests
{
    [Fact]
    public void Description_is_lowercased_and_trimmed() => Assert.Equal("запуск рекламы", TextNormalizer.Description("  Запуск   РЕКЛАМЫ "));

    [Fact]
    public void Minutes_formatting() => Assert.Equal("1 ч 30 мин", TextNormalizer.FormatMinutes(5400));

    [Fact]
    public void Ai_output_is_validated()
    {
        var json = JsonNode.Parse("""
            {"intent":"hack_the_planet","tasks":[{"client":"Polaris","project":null,"description":"x","durationMinutes":-5,"durationIsEstimated":true,"date":"2001-01-01"}],
             "taskNumber":null,"durationMinutes":null,"newDescription":null,"date":null,"dateTo":null,"dayOffKind":null,"clarifications":[]}
            """)!.AsObject();
        var p = OpenAiService.Validate(json, new DateOnly(2026, 11, 24));
        Assert.Equal(UserIntent.Unknown, p.Intent);
        Assert.Null(p.Tasks[0].DurationMinutes);
        Assert.Null(p.Tasks[0].Date);
    }

    [Fact]
    public void Seconds_are_added_stably_and_only_to_whole_minutes()
    {
        var a = TimesheetGenerator.WithSeconds(7, 300);
        Assert.InRange(a - 300, 1, 59);
        Assert.Equal(a, TimesheetGenerator.WithSeconds(7, 300));
        Assert.Equal(301, TimesheetGenerator.WithSeconds(7, 301));
        Assert.True(Enumerable.Range(1, 50).Select(i => TimesheetGenerator.WithSeconds(i, 600)).Distinct().Count() > 20);
    }

    [Fact]
    public void Same_task_detection()
    {
        Assert.True(WorkEntryService.SameTask("еженедельный отчет", "еженедельный отчет"));
        Assert.False(WorkEntryService.SameTask("дейли", "запуск рекламы"));
    }

    [Fact]
    public void Paginates_long_messages()
    {
        var text = string.Join("\n", Enumerable.Range(0, 400).Select(i => $"строка номер {i} с текстом"));
        var pages = TimesheetGenerator.Paginate(text, [[new Button("x", "y")]]);
        Assert.True(pages.Count > 1);
        Assert.All(pages, p => Assert.True(p.Text.Length <= 4096));
        Assert.NotNull(pages[^1].Buttons);
        Assert.Null(pages[0].Buttons);
    }
}
