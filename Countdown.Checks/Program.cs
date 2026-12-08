using System.Globalization;
using Countdown.Core;

CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
var date = new DateOnly(2026, 12, 6);
var checks = new (string Name, Action Run)[]
{
    ("Countdown transitions, formatting, and warning boundary", CheckCountdown),
    ("Input validation, sorted adjacent blocks, and immediate recalculation", CheckEdits),
    ("Restart, date rollover, and previous days", CheckPersistence),
    ("Malformed files and conflicting writes preserve data", CheckStorageFailures),
    ("Midnight countdown, legacy JSON, restart, and cross-date deletion", CheckMidnight),
    ("Cross-date overlap and extended time boundaries", CheckMidnightValidation),
    ("Quick countdown title, validation, elapsed time, and scheduled countdown recovery", CheckQuickCountdown),
    ("One-shot quick countdown completion", CheckQuickCompletion),
    ("Quick timer history timestamps, restart, and single active owner", CheckQuickTimerHistory),
    ("Interrupted quick timers resume or finish at their deadline", CheckQuickTimerRecovery),
    ("Quick timer history preserves files and retries failed completion writes", CheckQuickTimerHistoryFailures),
    ("Quick timer repeat restores the recorded title and original planned duration", CheckQuickTimerRepeat),
    ("Scheduled completion, midnight, cancellation, and quick countdown priority", CheckScheduledCompletion),
    ("Today projection preserves source states and counts recorded time only", CheckTodaySummary),
    ("Today projection keeps overnight ownership, separate from carryover display", CheckTodayCarryovers),
    ("Today date reads leave the live schedule in place and keep cross-date validation", CheckTodayDateReads),
    ("Primary screen widget width calculation and bounds", CheckWidgetWidths)
};

foreach (var (name, run) in checks)
{
    run();
    Console.WriteLine($"PASS {name}");
}

void CheckCountdown()
{
    var first = new TimeBlock(Guid.NewGuid(), new(9, 0), new(10, 0), "첫 블록");
    var second = new TimeBlock(Guid.NewGuid(), new(10, 30), new(11, 0), "다음 블록");
    TimeBlock[] blocks = [second, first];

    var before = CountdownRules.Calculate(blocks, At(7, 59, 59));
    Require(before.Status == CountdownStatus.Next && before.Next == first && before.RemainingText == "1:00:01",
        "earliest future block and hour formatting");
    Require(before.RemainingFraction == 1 && !before.IsUrgent, "waiting bar");

    var start = CountdownRules.Calculate(blocks, At(9, 0));
    Require(start.Status == CountdownStatus.Now && start.Current == first && start.Next == second,
        "inclusive start and later block");
    Require(start.RemainingText == "1:00:00" && start.RemainingFraction == 1, "full bar at start");
    var during = CountdownRules.Calculate(blocks, At(9, 30));
    Require(during.RemainingText == "30:00" && during.RemainingFraction == 0.5, "time until end");

    var five = CountdownRules.Calculate(blocks, At(9, 55));
    var urgent = CountdownRules.Calculate(blocks, At(9, 55, 1));
    Require(five.RemainingText == "05:00" && !five.IsUrgent, "normal color at 05:00");
    Require(urgent.RemainingText == "04:59" && urgent.IsUrgent, "red at 04:59");
    Require(CountdownRules.Calculate(blocks, At(9, 59, 59).AddMilliseconds(900)).RemainingText == "00:01",
        "no zero countdown before the end");

    var gap = CountdownRules.Calculate(blocks, At(10, 0));
    Require(gap.Status == CountdownStatus.Next && gap.Current is null && gap.Next == second
        && gap.RemainingText == "30:00", "exclusive end and gap countdown");
    var idle = CountdownRules.Calculate(blocks, At(11, 0));
    Require(idle.Status == CountdownStatus.Idle && idle.RemainingText == "00:00"
        && idle.Title == "No blocks left today" && idle.RemainingFraction == 0, "idle after last block");
    Require(CountdownRules.GetBlockStatus(first, At(8, 0)) == BlockStatus.Waiting
        && CountdownRules.GetBlockStatus(first, At(9, 0)) == BlockStatus.Active
        && CountdownRules.GetBlockStatus(first, At(10, 0)) == BlockStatus.Past, "row state boundaries");
    Require(CountdownRules.GetTimelineFraction(new(0, 0)) == 0
        && CountdownRules.GetTimelineFraction(new(6, 0)) == 0
        && CountdownRules.GetTimelineFraction(new(15, 0)) == 0.5, "06:00–24:00 timeline alignment");
}

void CheckEdits() => WithStore(store =>
{
    var schedule = new DaySchedule(store);
    schedule.Refresh(date);
    Require(schedule.Blocks.Count == 0 && schedule.LoadError is null, "first run starts empty");
    Require(!schedule.TryAdd("09:00", "10:00", "  ", out var titleError) && titleError == "Enter a task title.", "empty title rejected");
    Require(!schedule.TryAdd("09:60", "10:00", "잘못된 분", out var formatError) && formatError!.Contains("HH:mm"),
        "out-of-range minutes rejected");
    Require(!schedule.TryAdd("24:00", "24:15", "시작 범위 초과", out _), "24:00 is invalid as a start time");
    Require(!schedule.TryAdd("09:00", "09:00", "길이 없음", out var orderError) && orderError!.Contains("later than the start time"),
        "non-positive duration rejected");
    Require(schedule.TryAdd("10:00", "11:00", "나중", out _), "add later block");
    Require(!schedule.TryAdd("09:59", "10:30", "겹침", out var overlap) && overlap!.Contains("overlaps"), "overlap rejected");
    Require(schedule.TryAdd("09:00", "10:00", "  앞 블록  ", out _), "touching boundaries allowed");
    Require(schedule.TryAdd("00:00", "00:01", "자정", out _), "valid input before timeline start");
    Require(schedule.TryAdd("23:58", "23:59", "마지막 분", out _), "end at 23:59 allowed");
    var added = schedule.Blocks[1];
    Require(added.Title == "앞 블록" && added.RangeLabel == "09:00–10:00", "sorting, trimming, and range");
    Require(CountdownRules.Calculate(schedule.Blocks, At(9, 30)).Title == "앞 블록", "add affects timer immediately");
    Require(CountdownRules.Calculate(schedule.Blocks, At(10, 0)).Title == "나중", "adjacent block begins at exact end");
    Require(schedule.TryDelete(added.Id, out _), "delete succeeds");
    Require(CountdownRules.Calculate(schedule.Blocks, At(9, 30)).Title == "나중", "delete affects timer immediately");
});

void CheckPersistence() => WithStore(store =>
{
    var dayOne = new DaySchedule(store);
    dayOne.Refresh(date);
    Require(dayOne.TryAdd("09:00", "10:00", "오늘", out _), "save first date");
    var saved = dayOne.Blocks[0];
    var reopened = new DaySchedule(store);
    reopened.Refresh(date);
    Require(reopened.Blocks.Count == 1 && reopened.Blocks[0] == saved, "reload persisted block with stable ID");

    var tomorrow = date.AddDays(1);
    var dayTwo = new DaySchedule(store);
    dayTwo.Refresh(tomorrow);
    Require(dayTwo.Blocks.Count == 0, "new date starts empty");
    Require(dayTwo.TryAdd("10:00", "11:00", "내일", out _), "save second date");
    reopened.Refresh(tomorrow);
    Require(reopened.Blocks.Count == 1 && reopened.Blocks[0].Title == "내일", "load next date at rollover");
    reopened.Refresh(date);
    Require(reopened.Blocks.Count == 1 && reopened.Blocks[0] == saved, "preserve earlier date");
    Require(reopened.TryDelete(saved.Id, out _), "save deletion of last block");
    dayTwo.Refresh(date);
    Require(dayTwo.Blocks.Count == 0, "reopen date after deletion");
});

void CheckStorageFailures() => WithStore(store =>
{
    var path = store.GetFilePath(date);
    var nextDate = date.AddDays(1);
    var corrupt = "{bad json";
    File.WriteAllText(path, corrupt);
    File.WriteAllText(store.GetFilePath(nextDate), "[{}]");
    var schedule = new DaySchedule(store);
    schedule.Refresh(date);
    Require(schedule.LoadError is not null && schedule.LoadError.Contains(path), "parse error reports path");
    Require(!schedule.TryAdd("09:00", "10:00", "새 블록", out _), "corrupt day cannot be overwritten");
    Require(File.ReadAllText(path) == corrupt, "original corrupt bytes preserved");
    schedule.Refresh(nextDate);
    Require(schedule.LoadError is not null, "missing JSON fields fail validation");

    var cleanDate = nextDate.AddDays(2);
    var first = new DaySchedule(store);
    var stale = new DaySchedule(store);
    first.Refresh(cleanDate);
    stale.Refresh(cleanDate);
    Require(first.TryAdd("09:00", "10:00", "먼저 저장", out _), "first instance saves");
    var winningBytes = File.ReadAllBytes(store.GetFilePath(cleanDate));
    Require(!stale.TryAdd("10:00", "11:00", "오래된 목록", out var error) && error!.Contains("The schedule file changed"),
        "stale writer surfaces conflict");
    Require(stale.Blocks.Count == 0, "failed write leaves the in-memory schedule unchanged");
    var winningPath = store.GetFilePath(cleanDate);
    Require(File.ReadAllBytes(winningPath).SequenceEqual(winningBytes), "failed write leaves the file unchanged");

    if (OperatingSystem.IsWindows())
    {
        using var lockedFile = new FileStream(winningPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Require(!first.TryAdd("10:00", "11:00", "잠겨 있는 파일", out var lockedError)
            && lockedError!.Contains("Unable to save the schedule file"), "locked destination reports a save error");
        Require(first.Blocks.Count == 1, "failed replacement leaves the loaded schedule unchanged");
        Require(File.ReadAllBytes(winningPath).SequenceEqual(winningBytes), "failed replacement keeps the file bytes");
        Require(!Directory.EnumerateFiles(store.DirectoryPath, "*.tmp").Any(), "failed replacement removes temporary file");
    }

    var protectedDate = cleanDate.AddDays(3);
    var priorPath = store.GetFilePath(protectedDate.AddDays(-1));
    var today = new DaySchedule(store);
    today.Refresh(protectedDate);
    Require(today.TryAdd("09:00", "10:00", "읽을 수 있는 일정", out _), "save a valid day before damage to its predecessor");
    File.WriteAllText(priorPath, corrupt);
    var readableToday = new DaySchedule(store);
    readableToday.Refresh(protectedDate);
    Require(readableToday.LoadError is null && readableToday.AdjacentLoadError?.Contains(priorPath) == true
        && readableToday.Blocks.Count == 1, "report corrupt predecessor and load the valid current day");
    Require(readableToday.TryDelete(readableToday.Blocks[0].Id, out _), "remove a valid block despite corrupt predecessor");
    Require(File.ReadAllText(priorPath) == corrupt, "editing today's JSON preserves the corrupt predecessor");
});

void CheckMidnight() => WithStore(store =>
{
    const string legacyId = "253e23fc-a449-45e8-9aad-ac52f5d54d70";
    const string legacyJson = """
        [{"id":"253e23fc-a449-45e8-9aad-ac52f5d54d70","start":"08:00:00","end":"09:00:00","title":"기존 일정"}]
        """;
    var path = store.GetFilePath(date);
    File.WriteAllText(path, legacyJson);
    var schedule = new DaySchedule(store);
    schedule.Refresh(date);
    Require(schedule.LoadError is null && schedule.Blocks.Single().Id == Guid.Parse(legacyId), "read old JSON with no day offset");
    Require(File.ReadAllText(path) == legacyJson, "loading old JSON leaves its bytes intact");

    Require(schedule.TryAdd("23:45", "24:15", "자정 넘는 일정", out _), "add explicit overnight end");
    var overnight = schedule.Blocks[1];
    var before = CountdownRules.Calculate(schedule.Blocks, At(23, 59, 59));
    Require(before.Status == CountdownStatus.Now && before.Current?.Id == overnight.Id
        && before.RemainingText == "15:01" && before.RangeLabel == "23:45–24:15", "count down to next date before midnight");

    var tomorrow = date.AddDays(1);
    var midnight = tomorrow.ToDateTime(TimeOnly.MinValue);
    schedule.Refresh(tomorrow);
    var after = CountdownRules.Calculate(schedule.Blocks, midnight);
    Require(after.Status == CountdownStatus.Now && after.Current?.Id == overnight.Id
        && after.RemainingText == "15:00" && after.RemainingFraction == 0.5
        && after.RangeLabel == "23:45–24:15", "the same block and bar continue at midnight");
    Require(CountdownRules.GetBlockStatus(overnight, midnight) == BlockStatus.Active, "overnight row remains active at midnight");
    Require(schedule.TryAdd("08:00", "09:00", "다음 날짜 일정", out _), "save an independent next-date block");
    var tomorrowBytes = File.ReadAllBytes(store.GetFilePath(tomorrow));

    var reopened = new DaySchedule(store);
    reopened.Refresh(tomorrow);
    var resumed = CountdownRules.Calculate(reopened.Blocks, midnight.AddMinutes(10));
    Require(resumed.Current?.Id == overnight.Id && resumed.RemainingText == "05:00" && !resumed.IsUrgent,
        "restart after midnight restores the original block and warning boundary");
    var end = CountdownRules.Calculate(reopened.Blocks, midnight.AddMinutes(15));
    Require(end.Status == CountdownStatus.Next && end.Next?.Title == "다음 날짜 일정"
        && CountdownRules.GetBlockStatus(overnight, midnight.AddMinutes(15)) == BlockStatus.Past, "extended end is exclusive");

    Require(reopened.TryDelete(overnight.Id, out _), "delete the visible overnight block from the originating date");
    Require(reopened.Blocks.Single().Title == "다음 날짜 일정"
        && CountdownRules.Calculate(reopened.Blocks, midnight).Status == CountdownStatus.Next, "deletion updates the current day and countdown");
    Require(File.ReadAllBytes(store.GetFilePath(tomorrow)).SequenceEqual(tomorrowBytes), "deletion preserves the current day's saved JSON");
    reopened.Refresh(date);
    Require(reopened.Blocks.Single().Id == Guid.Parse(legacyId), "preserve the unrelated block in the original day's JSON");
    reopened.Refresh(tomorrow);
    Require(reopened.Blocks.Single().Title == "다음 날짜 일정", "the deleted block does not return after another load");
});

void CheckMidnightValidation() => WithStore(store =>
{
    var schedule = new DaySchedule(store);
    var yesterday = date.AddDays(-1);
    var tomorrow = date.AddDays(1);
    schedule.Refresh(date);
    var later = new DaySchedule(store);
    later.Refresh(tomorrow);
    Require(later.TryAdd("00:15", "00:30", "자정 이후 일정", out _), "schedule next-day block before overnight entry");

    Require(!schedule.TryAdd("23:45", "24:16", "다음 날짜와 겹침", out var overlap)
        && overlap!.Contains("overlaps"), "reject overlap into tomorrow even from an editor opened before the other write");
    Require(!schedule.TryAdd("23:45", "00:15", "명시되지 않은 날짜", out _), "same-day earlier end is invalid");
    Require(!schedule.TryAdd("23:58", "47:59", "24시간 초과", out _), "reject more than one day of duration");
    Require(!schedule.TryAdd("23:59", "24:60", "범위 초과", out _), "reject out-of-range extended minute");
    Require(!schedule.TryAdd("23:59", "48:00", "범위 초과", out _), "reject an end beyond the supported clock");
    Require(schedule.TryAdd("23:45", "24:15", "다음 날짜와 인접", out _), "accept touching next-day boundary");

    Require(!later.TryAdd("00:00", "00:14", "이전 날짜와 겹침", out overlap)
        && overlap!.Contains("overlaps"), "reject overlap from yesterday even from an editor opened before the other write");
    schedule.Refresh(tomorrow);
    Require(schedule.Blocks.Count == 2, "rejected overlap preserves both existing rows");

    schedule.Refresh(yesterday);
    Require(schedule.TryAdd("23:59", "24:00", "자정에 종료", out _), "allow midnight as an end time");
    schedule.Refresh(date);
    Require(schedule.TryAdd("00:00", "00:01", "자정에 시작", out _), "allow touching midnight across two dates");
    Require(schedule.Blocks.Count == 2, "block ending at midnight does not carry into the next day's rows");

    schedule.Refresh(tomorrow.AddDays(2));
    Require(schedule.TryAdd("23:59", "47:59", "24시간 일정", out _), "allow the maximum 24-hour duration");
});

void CheckQuickCountdown()
{
    var clock = new ManualTimestampProvider();
    var quick = new QuickCountdown(clock);
    Require(quick.GetState() is null, "quick mode is initially off");
    foreach (var bad in new[] { "", "0", "-1", "1.5", "abc", "1441", "2147483648" })
        Require(!quick.TryStart("제목", bad, out var error) && !string.IsNullOrWhiteSpace(error), $"reject invalid minutes '{bad}'");

    TimeBlock[] blocks = [new(Guid.NewGuid(), new TimeOnly(9, 0), new TimeOnly(10, 0), "예약 일정")];
    Require(quick.TryStart("  글쓰기 집중  ", "6", out _)
        && quick.GetState() is { Title: "글쓰기 집중", RemainingText: "06:00", RemainingFraction: 1, IsUrgent: false },
        "quick mode starts with its own duration and trimmed Korean title");
    clock.Advance(TimeSpan.FromMinutes(1));
    Require(quick.GetState() is { Title: "글쓰기 집중", RemainingText: "05:00", IsUrgent: false },
        "timer keeps its title while counting down and the warning is off at five minutes");
    clock.Advance(TimeSpan.FromSeconds(1));
    Require(quick.GetState() is { RemainingText: "04:59", IsUrgent: true }, "quick warning starts at 04:59");
    Require(!quick.TryStart("제목 변경 시도", "0", out _) && quick.GetState() is { Title: "글쓰기 집중", RemainingText: "04:59" },
        "invalid restart preserves the active title and countdown");
    Require(CountdownRules.Calculate(blocks, At(9, 58)).RemainingText == "02:00", "scheduled countdown remains independent");
    clock.Advance(TimeSpan.FromSeconds(298.5));
    Require(quick.GetState() is { RemainingText: "00:01" }, "quick countdown displays a second until deadline");
    clock.Advance(TimeSpan.FromSeconds(0.5));
    Require(quick.GetState() is null, "quick mode automatically clears at the deadline");
    Require(CountdownRules.Calculate(blocks, At(10, 0)).Status == CountdownStatus.Idle, "schedule can be displayed after quick expiry");

    Require(quick.TryStart(" \t ", "1440", out _) && quick.GetState() is { Title: "Quick timer", RemainingText: "24:00:00" },
        "maximum duration is valid and blank title uses the default");
    Require(quick.TryStart("새 타이머", "1", out _)
        && quick.GetState() is { Title: "새 타이머", RemainingText: "01:00", RemainingFraction: 1 },
        "valid restart replaces the title and resets the deadline");
    quick.Stop();
    quick.Stop();
    Require(quick.GetState() is null, "stop clears mode and can run twice");
}

static void CheckQuickCompletion()
{
    var clock = new ManualTimestampProvider();
    var quick = new QuickCountdown(clock);
    Require(quick.GetState(out var completed) is null && completed is null, "inactive quick countdown has no completion");
    Require(quick.TryStart(" 글쓰기 ", "1", out _), "start a quick countdown");
    clock.Advance(TimeSpan.FromSeconds(59.5));
    Require(!quick.TryStart("잘못된 시간", "0", out _), "invalid start rejects the new countdown");
    Require(quick.GetState(out completed) is { RemainingText: "00:01" } && completed is null,
        "quick countdown remains active before the exact deadline");
    clock.Advance(TimeSpan.FromSeconds(0.5));
    Require(quick.GetState(out completed) is null && completed == "글쓰기", "natural expiration reports the quick countdown title");
    Require(quick.GetState(out completed) is null && completed is null, "quick completion is consumed once");

    Require(quick.TryStart("수동 중지", "1", out _), "start a countdown to stop");
    quick.Stop();
    clock.Advance(TimeSpan.FromMinutes(2));
    Require(quick.GetState(out completed) is null && completed is null, "stopping does not produce a completion");
    Require(quick.TryStart(" ", "1", out _), "start without a title");
    clock.Advance(TimeSpan.FromMinutes(2));
    Require(quick.GetState(out completed) is null && completed == "Quick timer", "a late sample reports the default title");
}

void CheckScheduledCompletion()
{
    var first = new TimeBlock(Guid.NewGuid(), new(9, 0), new(10, 0), "첫 블록");
    var second = new TimeBlock(Guid.NewGuid(), new(10, 0), new(11, 0), "인접 블록");
    var completion = new ScheduledCompletion();
    Require(completion.Observe(first, At(8, 0)) is null && completion.Observe(null, At(10, 0)) is null,
        "a next block or startup after its deadline does not emit completion");
    Require(completion.Observe(first, At(9, 59, 59)) is null, "watch a displayed active block before it ends");
    Require(completion.Observe(second, At(10, 0)) == first.Title, "an adjacent handoff reports the finishing block at its exact end");
    Require(completion.Observe(second, At(10, 0)) is null, "sampling the boundary again does not repeat completion");
    Require(completion.Observe(null, At(12, 0)) == second.Title, "a delayed sample reports a watched block whose deadline was crossed");
    Require(completion.Observe(first, At(9, 59)) is null && completion.Observe(null, At(10, 0)) is null,
        "clock rewind does not re-emit an already completed block");

    var cancelled = new ScheduledCompletion();
    cancelled.Observe(first, At(9, 59));
    cancelled.Forget(first.Id);
    Require(cancelled.Observe(second, At(10, 0)) is null, "deleting a watched block never produces a completion");
    cancelled.Observe(null, At(10, 59));
    Require(cancelled.Observe(null, At(11, 0)) is null, "a block that disappeared early is no longer watched");

    var suppressed = new ScheduledCompletion();
    suppressed.Observe(first, At(9, 59));
    Require(suppressed.Observe(second, At(10, 0), observeForAlarm: false) is null,
        "quick countdown priority clears the previously watched block at the boundary");
    Require(suppressed.Observe(second, At(10, 1)) is null && suppressed.Observe(null, At(11, 0)) == second.Title,
        "a scheduled timer seen after quick mode can still complete");

    var midnight = new TimeBlock(Guid.NewGuid(), new(23, 45), new(0, 0), "자정 종료", true, date);
    var overnight = new TimeBlock(Guid.NewGuid(), new(23, 45), new(0, 15), "자정 이후 종료", true, date);
    var tomorrow = date.AddDays(1);
    Require(completion.Observe(midnight, At(23, 59, 59)) is null
        && completion.Observe(null, tomorrow.ToDateTime(new(0, 0))) == midnight.Title,
        "a date rollover reports completion even though the finished block is absent from the new date");
    Require(completion.Observe(overnight, At(23, 59, 59)) is null
        && completion.Observe(overnight, tomorrow.ToDateTime(new(0, 0))) is null
        && completion.Observe(null, tomorrow.ToDateTime(new(0, 15))) == overnight.Title,
        "an overnight watcher reports completion at its absolute end on the next date");
}

static void CheckQuickTimerHistory() => WithStore(scheduleStore =>
{
    var store = new JsonQuickTimerStore(scheduleStore.DirectoryPath);
    var started = new DateTimeOffset(2026, 12, 6, 23, 59, 45, TimeSpan.Zero);
    var clock = new ManualTimestampProvider(started);
    using var quick = new QuickCountdown(clock, store);
    quick.LoadHistory();
    var empty = quick.Records;
    Require(!quick.TryStart("Bad minutes", "0", out _) && ReferenceEquals(quick.Records, empty)
        && !File.Exists(store.FilePath), "invalid input leaves history untouched");

    Require(quick.TryStart("  자정 넘는 타이머  ", "1", out _), "start writes history before exposing the timer");
    var record = quick.Records.Single();
    Require(record.Title == "자정 넘는 타이머" && record.Status == QuickTimerStatus.InProgress && record.EndedAt is null
        && record.StartedAt == started && record.PlannedEndAt == started.AddMinutes(1)
        && record.PlannedEndAt.Date != record.StartedAt.Date, "active history records the exact start and next-date deadline");
    var activeSnapshot = quick.Records;
    clock.Advance(TimeSpan.FromSeconds(36));
    Require(quick.GetState() is { RemainingText: "00:24" } && ReferenceEquals(quick.Records, activeSnapshot),
        "midnight and normal ticks preserve the active record and snapshot reference");
    Require(!quick.TryStart("Duplicate", "1", out _) && ReferenceEquals(quick.Records, activeSnapshot),
        "starting twice does not add another persisted timer");

    using var other = new QuickCountdown(clock, store);
    other.LoadHistory();
    Require(other.Records.Single() == record && other.GetState() is null && !other.TryStart("Other", "1", out _),
        "a second app can read history but cannot take over a running timer");

    clock.Advance(TimeSpan.FromSeconds(30));
    Require(quick.GetState(out var completed) is null && completed == record.Title, "a later tick emits completion once");
    Require(quick.Records.Single() == (record with { Status = QuickTimerStatus.Completed, EndedAt = record.PlannedEndAt }),
        "completion records the deadline rather than the late observation time");
    Require(quick.GetState(out completed) is null && completed is null, "subsequent ticks do not append or emit again");

    var secondStarted = clock.GetUtcNow();
    Require(other.TryStart("Stopped early", "2", out _), "a released active lease allows another app to start");
    clock.Advance(TimeSpan.FromMilliseconds(12_750));
    other.Stop();
    var second = other.Records.Single(item => item.Title == "Stopped early");
    Require(second.StartedAt == secondStarted && second.EndedAt == clock.GetUtcNow() && second.Status == QuickTimerStatus.Stopped,
        "normal stop retains the actual wall-clock timestamp including fractions of a second");
    Require(other.Records.Count == 2, "writing from a stale session preserves the preceding completed record");

    Require(other.TryStart("Clock moved backwards", "2", out _), "start a timer before changing the wall clock");
    var moved = other.Records.Single(item => item.Title == "Clock moved backwards");
    clock.Advance(TimeSpan.FromSeconds(7));
    clock.AdjustWall(TimeSpan.FromMinutes(-30));
    other.Stop();
    Require(other.Records.Single(item => item.Id == moved.Id).EndedAt == moved.StartedAt.AddSeconds(7),
        "rewinding the wall clock before start uses elapsed time for a non-backwards interval");

    using var reopened = new QuickCountdown(clock, store);
    reopened.LoadHistory();
    Require(reopened.Records.SequenceEqual(other.Records) && reopened.GetState(out completed) is null && completed is null,
        "completed and stopped entries reopen without triggering an alarm");
});

static void CheckQuickTimerRecovery() => WithStore(scheduleStore =>
{
    var store = new JsonQuickTimerStore(scheduleStore.DirectoryPath);
    var started = new DateTimeOffset(2026, 12, 6, 23, 59, 50, TimeSpan.Zero);
    byte[] interruptedFile;
    QuickTimerBlock original;
    using (var seed = new QuickCountdown(new ManualTimestampProvider(started), store))
    {
        Require(seed.TryStart("Recover me", "2", out _), "write the in-progress history fixture");
        original = seed.Records.Single();
        interruptedFile = File.ReadAllBytes(store.FilePath);
    }

    File.WriteAllBytes(store.FilePath, interruptedFile);
    var clock = new ManualTimestampProvider(started.AddSeconds(70));
    using (var reopened = new QuickCountdown(clock, store))
    {
        reopened.LoadHistory();
        Require(reopened.Records.Single() == original && reopened.GetState() is { RemainingText: "00:50" },
            "restart after midnight resumes an unexpired block at its original identity and deadline");
        clock.Advance(TimeSpan.FromSeconds(50));
        Require(reopened.GetState(out var completed) is null && completed == original.Title
            && reopened.Records.Single().EndedAt == original.PlannedEndAt, "the resumed block completes naturally");
    }

    File.WriteAllBytes(store.FilePath, interruptedFile);
    var later = new ManualTimestampProvider(started.AddHours(1));
    using var expired = new QuickCountdown(later, store);
    expired.LoadHistory();
    Require(expired.GetState(out var staleAlarm) is null && staleAlarm is null
        && expired.Records.Single() == (original with { Status = QuickTimerStatus.Completed, EndedAt = original.PlannedEndAt }),
        "restart after the deadline finalizes history without replaying an overdue alarm");

    using var next = new QuickCountdown(later, store);
    next.LoadHistory();
    Require(next.Records.SequenceEqual(expired.Records) && next.GetState(out staleAlarm) is null && staleAlarm is null,
        "startup reconciliation is persisted and idempotent");
    Require(next.TryStart("Stopped after expiry", "1", out _), "start a timer for the stop-after-deadline case");
    later.Advance(TimeSpan.FromSeconds(61));
    next.Stop();
    var finished = next.Records.Single(item => item.Title == "Stopped after expiry");
    Require(finished.Status == QuickTimerStatus.Completed && finished.EndedAt == finished.PlannedEndAt
        && next.GetState(out staleAlarm) is null && staleAlarm is null, "stopping after the deadline records completion without an alarm");
});

static void CheckQuickTimerHistoryFailures() => WithStore(scheduleStore =>
{
    var store = new JsonQuickTimerStore(scheduleStore.DirectoryPath);
    var clock = new ManualTimestampProvider();
    var invalid = "{invalid JSON}";
    File.WriteAllText(store.FilePath, invalid);
    using var quick = new QuickCountdown(clock, store);
    quick.LoadHistory();
    Require(quick.StorageError?.Contains(store.FilePath, StringComparison.Ordinal) == true
        && quick.Records.Count == 0, "corrupt history reports the original path");
    Require(!quick.TryStart("Cannot persist", "1", out _) && quick.GetState() is null
        && File.ReadAllText(store.FilePath) == invalid, "a failed start neither runs nor overwrites corrupt history");

    File.WriteAllText(store.FilePath, "[]");
    Require(quick.TryStart("Can complete", "1", out _) && quick.StorageError is null, "a start recovers after file repair");
    if (!OperatingSystem.IsWindows())
        return;

    var originallySaved = File.ReadAllBytes(store.FilePath);
    using (var locked = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        clock.Advance(TimeSpan.FromSeconds(65));
        Require(quick.GetState(out var completed) is null && completed == "Can complete"
            && quick.Records.Single().Status == QuickTimerStatus.Completed && quick.StorageError is not null,
            "a locked file does not stop natural completion and notification");
        Require(File.ReadAllBytes(store.FilePath).SequenceEqual(originallySaved)
            && quick.GetState(out completed) is null && completed is null, "failed saves preserve the old bytes without re-emitting completion");
    }

    clock.Advance(TimeSpan.FromSeconds(5));
    Require(quick.GetState(out var repeated) is null && repeated is null && quick.StorageError is null,
        "the pending write retries once the file becomes writable");
    using var reopened = new QuickCountdown(clock, store);
    reopened.LoadHistory();
    Require(reopened.Records.SequenceEqual(quick.Records) && reopened.Records.Count == 1,
        "the retry merges one finalized record rather than appending a duplicate");
});

static void CheckQuickTimerRepeat() => WithStore(scheduleStore =>
{
    var store = new JsonQuickTimerStore(scheduleStore.DirectoryPath);
    var clock = new ManualTimestampProvider();
    QuickTimerBlock stopped;
    QuickTimerBlock completed;
    using (var seed = new QuickCountdown(clock, store))
    {
        Require(seed.TryStart("완료한 업무", "1", out _), "start the timer that will finish");
        clock.Advance(TimeSpan.FromSeconds(65));
        Require(seed.GetState(out var alarm) is null && alarm == "완료한 업무", "complete the first timer naturally");
        completed = seed.Records.Single();

        Require(seed.TryStart("Deep work", "47", out _), "start the timer that will be stopped");
        clock.Advance(TimeSpan.FromSeconds(343));
        seed.Stop();
        stopped = seed.Records.Single(item => item.Id != completed.Id);
    }

    using var quick = new QuickCountdown(clock, store);
    quick.LoadHistory();
    var original = quick.Records;
    Require(original.SequenceEqual([completed, stopped]), "reload the saved source records");
    Require(!quick.TryRepeat(Guid.NewGuid(), out var missing) && missing is not null && ReferenceEquals(quick.Records, original),
        "an unknown history row does not start a timer or mutate data");

    var now = clock.GetUtcNow();
    Require(quick.TryRepeat(stopped.Id, out _) && quick.GetState() is { Title: "Deep work", RemainingText: "47:00" },
        "repeat uses all 47 planned minutes, even though the source stopped after 343 seconds");
    var repeated = quick.Records.Single(item => item.Status == QuickTimerStatus.InProgress);
    Require(repeated.Id != stopped.Id && repeated.StartedAt == now && repeated.PlannedEndAt == now.AddMinutes(47)
        && quick.Records.Take(2).SequenceEqual(original), "repeat creates a separate record and preserves original rows");
    var whileActive = quick.Records;
    Require(!quick.TryRepeat(completed.Id, out _) && !quick.TryRepeat(repeated.Id, out _)
        && ReferenceEquals(quick.Records, whileActive) && quick.GetState() is { Title: "Deep work", RemainingText: "47:00" },
        "neither a past row nor the in-progress row can replace an active quick timer");
    quick.Stop();

    clock.Advance(TimeSpan.FromSeconds(1));
    Require(quick.TryRepeat(completed.Id, out _) && quick.GetState() is { Title: "완료한 업무", RemainingText: "01:00" },
        "a completed source can be repeated with its original title and duration");
    quick.Stop();
    using var reopened = new QuickCountdown(clock, store);
    reopened.LoadHistory();
    Require(reopened.Records.Count == 4 && reopened.Records.SequenceEqual(quick.Records)
        && reopened.Records.Take(2).SequenceEqual(original), "both new timers and the unchanged source records persist");

    using var memory = new QuickCountdown(clock);
    Require(memory.TryStart("Reference", "4", out _), "create an in-memory repeat source");
    memory.Stop();
    var reference = memory.Records.Single();
    Require(memory.TryStart("Active", "2", out _) && !memory.TryRepeat(reference.Id, out _)
        && memory.GetState() is { Title: "Active", RemainingText: "02:00" } && memory.Records.Count == 2,
        "repeat also refuses to replace an active timer in memory");
});

static void CheckTodaySummary()
{
    var day = new DateOnly(2026, 12, 8);
    var now = AtLocal(day, 10, 0);
    TimeBlock[] plans =
    [
        new(Guid.NewGuid(), new(8, 0), new(9, 0), "Past plan", OriginDate: day),
        new(Guid.NewGuid(), new(9, 30), new(10, 30), "Active plan", OriginDate: day),
        new(Guid.NewGuid(), new(11, 0), new(12, 0), "Future plan", OriginDate: day)
    ];
    QuickTimerBlock[] quick =
    [
        new(Guid.NewGuid(), "Research", AtLocal(day, 7, 0), AtLocal(day, 7, 30), AtLocal(day, 7, 30), QuickTimerStatus.Completed),
        new(Guid.NewGuid(), "Research", AtLocal(day, 8, 0), AtLocal(day, 8, 45), AtLocal(day, 8, 10, 20), QuickTimerStatus.Stopped),
        new(Guid.NewGuid(), "Review", AtLocal(day, 9, 0), AtLocal(day, 9, 15), AtLocal(day, 9, 25), QuickTimerStatus.Stopped),
        new(Guid.NewGuid(), "Writing", AtLocal(day, 9, 50), AtLocal(day, 10, 15), null, QuickTimerStatus.InProgress)
    ];

    var view = TodayProjection.Build(day, plans, quick, now, "A read diagnostic");
    Require(view.Date == day && view.LoadError == "A read diagnostic" && view.Blocks.Count == 7,
        "a combined day includes overlapping sources and preserves read errors");
    Require(view.Blocks.Where(block => !block.IsQuick).Select(block => block.Status).SequenceEqual(
        [TodayBlockStatus.Planned, TodayBlockStatus.InProgress, TodayBlockStatus.Planned])
        && view.Blocks.Where(block => !block.IsQuick).All(block => block.ActualEnd is null),
        "scheduled rows distinguish an active wall-clock span without fabricating historical outcomes");
    Require(view.Blocks.Where(block => block.IsQuick).Select(block => block.Status).SequenceEqual(
        [TodayBlockStatus.Completed, TodayBlockStatus.StoppedEarly, TodayBlockStatus.Overtime, TodayBlockStatus.InProgress]),
        "recorded outcomes map to display states including an actual late end");
    var early = view.Blocks.Single(block => block.Id == quick[1].Id);
    var late = view.Blocks.Single(block => block.Id == quick[2].Id);
    Require(early.ActualEnd == quick[1].EndedAt && early.DisplayEnd == early.PlannedEnd
        && late.DisplayEnd == late.ActualEnd, "stopped segments retain their planned remainder and overtime displays the actual end");

    var summary = view.Summary;
    Require(summary.Focused == TimeSpan.FromMinutes(75) + TimeSpan.FromSeconds(20)
        && summary.FinishedCount == 3 && summary.CompletedCount == 2 && summary.Overtime == TimeSpan.FromMinutes(10),
        "focused time and finished counts come from recorded and elapsed quick work only");
    Require(summary.Tasks.SequenceEqual([
        new TodayTaskTotal("Research", TimeSpan.FromMinutes(40) + TimeSpan.FromSeconds(20), 2),
        new TodayTaskTotal("Review", TimeSpan.FromMinutes(25), 1),
        new TodayTaskTotal("Writing", TimeSpan.FromMinutes(10), 1)]),
        "positive task totals group by saved title and sort by total elapsed time");

    var onlyPlan = TodayProjection.Build(day, plans, [], AtLocal(day, 23, 45));
    Require(onlyPlan.Summary.FinishedCount == 0 && onlyPlan.Summary.Tasks.Count == 0
        && onlyPlan.Summary.Focused == TimeSpan.Zero && onlyPlan.Blocks.All(block => block.Status == TodayBlockStatus.Planned),
        "elapsed planned rows remain visible and do not imply focus or completion");
    var stale = TodayProjection.Build(day, [], [quick[^1]], AtLocal(day, 11, 0));
    Require(stale.Summary.Focused == TimeSpan.FromMinutes(25) && stale.Summary.Overtime == TimeSpan.Zero
        && stale.Summary.FinishedCount == 0, "a stale running record stops accruing at its planned deadline");
}

static void CheckTodayCarryovers()
{
    var yesterday = new DateOnly(2026, 12, 7);
    var today = yesterday.AddDays(1);
    var now = AtLocal(today, 0, 10);
    var plan = new TimeBlock(Guid.NewGuid(), new(23, 45), new(0, 15), "Late plan", EndsNextDay: true, OriginDate: yesterday);
    var overnight = new QuickTimerBlock(Guid.NewGuid(), "Late quick", AtLocal(yesterday, 23, 50),
        AtLocal(today, 0, 5), AtLocal(today, 0, 5), QuickTimerStatus.Completed);
    var midnight = new QuickTimerBlock(Guid.NewGuid(), "Finishes at midnight", AtLocal(yesterday, 23, 30),
        AtLocal(today, 0, 0), AtLocal(today, 0, 0), QuickTimerStatus.Completed);

    var owned = TodayProjection.Build(yesterday, [plan], [overnight, midnight], now);
    Require(owned.Blocks.Count == 3 && owned.Blocks.All(block => block.Date == yesterday)
        && owned.Summary.Focused == TimeSpan.FromMinutes(45), "the owner date receives the full duration across midnight");
    Require(owned.Blocks.Single(block => block.Id == plan.Id).DisplayEnd.DateTime == today.ToDateTime(new TimeOnly(0, 15)),
        "24:15 stays next day in the data; only a renderer clips it at midnight");
    var following = TodayProjection.Build(today, [plan], [overnight, midnight], now);
    Require(following.Blocks.Count == 0 && following.Summary.FinishedCount == 0, "the next day does not own previous rows");
    var carry = TodayProjection.Build(today, [plan], [overnight, midnight], now, includeCarryovers: true);
    Require(carry.Blocks.Select(block => block.Id).SequenceEqual([plan.Id, overnight.Id])
        && carry.Blocks[0].Status == TodayBlockStatus.InProgress && carry.Summary.Focused == TimeSpan.Zero
        && carry.Summary.FinishedCount == 0, "carryover affects only the widget lane; a row ending at midnight is excluded");

    var savedOffset = new DateTimeOffset(yesterday.ToDateTime(new TimeOnly(23, 59)), TimeSpan.FromHours(-12));
    var shifted = new QuickTimerBlock(Guid.NewGuid(), "Saved local date", savedOffset, savedOffset.AddMinutes(1),
        savedOffset.AddMinutes(1), QuickTimerStatus.Completed);
    var savedDay = TodayProjection.Build(yesterday, [], [shifted], savedOffset.AddHours(1));
    Require(savedDay.Blocks.Single().Start.Offset == savedOffset.Offset, "quick history retains its saved start date and offset");
}

static void CheckTodayDateReads() => WithStore(store =>
{
    var date = new DateOnly(2026, 12, 8);
    var live = new DaySchedule(store);
    live.Refresh(date);
    Require(live.TryAdd("10:00", "11:00", "Original live block", out _), "seed the live date");
    var original = live.Blocks;

    var editing = new DaySchedule(store);
    editing.Refresh(date.AddDays(-1));
    Require(editing.TryAdd("23:45", "24:15", "Previous day carryover", out _), "save an overnight plan on the previous day");
    editing.Refresh(date);
    Require(!editing.TryAdd("00:00", "00:14", "Overlaps carryover", out _)
        && editing.TryAdd("00:15", "01:00", "Starts at the carryover end", out _), "date-addressed entry keeps cross-day overlap rules");
    var future = date.AddMonths(1);
    editing.Refresh(future);
    Require(editing.TryAdd("14:00", "15:00", "Next month plan", out _), "save a plan on the selected future date");

    var yesterday = live.ReadOwned(date.AddDays(-1));
    var today = live.ReadOwned(date);
    var nextMonth = live.ReadOwned(future);
    Require(yesterday.Error is null && yesterday.Blocks.Single().OriginDate == date.AddDays(-1)
        && today.Error is null && today.Blocks.Count == 2 && today.Blocks.All(block => block.OriginDate == date)
        && nextMonth.Error is null && nextMonth.Blocks.Single().Title == "Next month plan",
        "day and month reads return all requested owner dates without inserting carryovers");
    Require(live.Date == date && ReferenceEquals(live.Blocks, original), "historical browsing does not change the live schedule");
    live.Refresh(date);
    Require(ReferenceEquals(live.Blocks, original), "normal live ticks do not reload the same date");
    live.Refresh(date, forceReload: true);
    Require(live.Date == date && live.Blocks.Count == 3 && live.Blocks[0] == yesterday.Blocks.Single(),
        "a force refresh updates the live schedule and retains the current carryover");

    var badDate = future.AddDays(1);
    var badPath = store.GetFilePath(badDate);
    File.WriteAllText(badPath, "{not JSON}");
    var bad = live.ReadOwned(badDate);
    Require(bad.Blocks.Count == 0 && bad.Error?.Contains(badPath, StringComparison.Ordinal) == true
        && File.ReadAllText(badPath) == "{not JSON}" && live.LoadError is null && live.Date == date,
        "browsing an unreadable day reports a local read error and preserves both file and live state");
});

static DateTimeOffset AtLocal(DateOnly date, int hour, int minute, int second = 0)
{
    var civil = date.ToDateTime(new TimeOnly(hour, minute, second));
    return new DateTimeOffset(civil, TimeZoneInfo.Local.GetUtcOffset(civil));
}

static void CheckWidgetWidths()
{
    Require(WidgetWidths.FromScreenWidth(2560) == new WidgetWidths(300, 460), "4K at 150% uses the reference width");
    Require(WidgetWidths.FromScreenWidth(1280) == new WidgetWidths(150, 230), "FHD at 150% uses half the reference width");
    Require(WidgetWidths.FromScreenWidth(1536) == new WidgetWidths(180, 276), "FHD at 125% uses 60% of the reference width");
    Require(WidgetWidths.FromScreenWidth(1366.4) == new WidgetWidths(160, 246), "fractional widths round to whole DIPs");
    Require(WidgetWidths.FromScreenWidth(1024) == new WidgetWidths(150, 230), "very small screens retain readable minimum widths");
    Require(WidgetWidths.FromScreenWidth(200) == new WidgetWidths(150, 200), "expanded width does not exceed a tiny screen");
    Require(WidgetWidths.FromScreenWidth(99.5) == new WidgetWidths(99.5, 99.5), "both widths fit even below the compact minimum");
    Require(WidgetWidths.FromScreenWidth(3840) == new WidgetWidths(300, 460), "wider screens keep the reference maximum");
    foreach (var invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -1, 0 })
        Require(WidgetWidths.FromScreenWidth(invalid) == new WidgetWidths(300, 460), "invalid width uses the reference fallback");
}

DateTime At(int hour, int minute, int second = 0) => date.ToDateTime(new TimeOnly(hour, minute, second));

static void Require(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException($"Check failed: {name}");
}

static void WithStore(Action<JsonScheduleStore> run)
{
    var folder = Directory.CreateTempSubdirectory("TimeBlockCountdown.Checks-");
    try
    {
        run(new JsonScheduleStore(folder.FullName));
    }
    finally
    {
        foreach (var file in folder.EnumerateFiles())
            file.Delete();
        folder.Delete();
    }
}

sealed class ManualTimestampProvider(DateTimeOffset? initial = null) : TimeProvider
{
    private readonly DateTimeOffset _initial = (initial ?? new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero)).ToUniversalTime();
    private long _timestamp;
    private TimeSpan _wallAdjustment;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override long GetTimestamp() => _timestamp;
    public override DateTimeOffset GetUtcNow() => _initial + TimeSpan.FromTicks(_timestamp) + _wallAdjustment;

    public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    public void AdjustWall(TimeSpan adjustment) => _wallAdjustment += adjustment;
}
