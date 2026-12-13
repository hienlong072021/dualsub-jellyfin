using Jellyfin.Plugin.DualSub;

const double duration = 3900;
var rng = new Random(711);
var dialogue = new List<Cue>();
for (double t = 0; t < duration-8;)
{
    t += .5 + rng.NextDouble() * 3.3;
    double end = t + .7 + rng.NextDouble() * 3.5;
    dialogue.Add(new(t,end,"Replik")); t = end;
}
var windows = new List<SpeechWindow>();
for (int i = 0; i < 9; i++)
{
    double start = Math.Round((duration * (.075 + i * .105) - 28) * 10) / 10;
    var speech = Enumerable.Range(0,560).Select(k =>
    {
        double time = start + (k+.5) / 10;
        bool voiced = dialogue.Any(c => c.Start+.08 <= time && c.End-.07 > time);
        return Math.Clamp((voiced ? .85 : .1) + (rng.NextDouble()-.5)*.35,0,1);
    }).ToArray();
    windows.Add(new(start,speech));
}
void Assert(bool outcome,string details) { if(!outcome) throw new Exception(details); Console.WriteLine("OK "+details); }
SubtitleTrack Shift(Language lang,double speed,double shift) => new(lang,dialogue.Select(c => new Cue((c.Start-shift)/speed,(c.End-shift)/speed,c.Text)).ToList(),"test");
foreach(var (lang,rate,offset) in new[]{(Language.Danish,1d,3.6),(Language.Vietnamese,25d/24,-5.2),(Language.Danish,1.001,1.2)})
{
    var fit = Synchronizer.Fit(Shift(lang,rate,offset),windows,duration,default);
    Assert(fit.Reliable && Math.Abs(fit.At(200)-(rate*200+offset))<.45 &&
        Math.Abs(fit.At(3750)-(rate*3750+offset))<.45,$"{lang.Code} rate {fit.Rate:F6} offset {fit.Offset:F2}");
}
var broken = new SubtitleTrack(Language.Vietnamese, dialogue.Select(c => c.Start>1900 ? c with {Start=c.Start+13,End=c.End+13} : c).ToList(),"test");
Assert(Synchronizer.Fit(broken,windows,duration,default) is { Reliable: false, Reason.Length: > 0 },
    "different edit requires review with an explanation");
Assert(Synchronizer.Fit(broken,[],duration,default) is { Reliable: false, Reason: var reason } &&
    reason!.Contains("for lidt tydelig tale"), "silent film explains the lack of reliable audio");
var embedded = new SubtitleTrack(Language.Vietnamese, dialogue, "I videofilen", EmbeddedIndex: 2);
Assert(Synchronizer.FitEmbedded(Shift(Language.English,1,0),embedded,duration,default) is
    { Reliable: true, MatchedEmbedded: true, Rate: 1, Offset: 0 }, "strong embedded match keeps the original timestamps");
var shiftedEmbedded = Synchronizer.FitEmbedded(Shift(Language.English,1.001,3.6),embedded,duration,default);
Assert(shiftedEmbedded is { Reliable: true, MatchedEmbedded: true } &&
    Math.Abs(shiftedEmbedded.At(200)-203.8)<.25 &&
    Math.Abs(shiftedEmbedded.At(3750)-3757.35)<.25, "strong embedded match corrects offset and drift");
var farFromVideo = new SubtitleTrack(Language.English, dialogue.Select((cue,index) =>
{
    double shift = 125 + (cue.Start > 1900 ? 24 : 0);
    return cue with { Start = cue.Start + shift, End = cue.End + shift, Text = "English cue " + index };
}).ToList(), "Undertekstfil");
var transferred = Synchronizer.FitEmbedded(farFromVideo,embedded,duration,default);
Assert(transferred is { Reliable: true, TimeMap: not null } &&
    farFromVideo.Cues.Zip(dialogue).All(pair =>
        transferred.At(pair.First.Start) == pair.Second.Start && transferred.At(pair.First.End) == pair.Second.End),
    "matching cue structure borrows timestamps through a large offset and a mid-episode jump");
Assert((transferred! with { Offset = .6 }).At(farFromVideo.Cues[0].Start) == dialogue[0].Start + .6,
    "the preview and save can apply a manual offset to borrowed timestamps");
var missingScene = farFromVideo with { Cues = farFromVideo.Cues.Where(cue => cue.Start is < 1400 or > 1490).ToArray() };
var wrongTiming = farFromVideo with { Cues = farFromVideo.Cues.Select((cue,index) =>
    index % 3 == 0 ? cue with { End = cue.Start + .4 } : cue).ToArray() };
Assert(Synchronizer.FitEmbedded(missingScene,embedded,duration,default) == null &&
    Synchronizer.FitEmbedded(wrongTiming,embedded,duration,default) == null &&
    Synchronizer.FitEmbedded(embedded,embedded,duration,default) == null &&
    Synchronizer.FitEmbedded(Shift(Language.English,1,0),embedded with {
        Cues=dialogue.Where(c => c.Start < duration / 3).ToArray()
    },duration,default) == null, "missing dialogue, unrelated cue structure, self-matches and incomplete references stay unverified");
var lines=Subtitles.Parse("1\n00:00:01,000 --> 00:00:03,020\n<i>ÆØÅ</i>\nđược\n\n2\n00:01:12,400 --> 00:01:13,200\nEn til\n");
Assert(lines.Count==2 && lines[0].Text=="ÆØÅ\nđược" && lines[1].Start==72.4,"SRT keeps multibyte text and line breaks");
var identity=new Alignment(1,0,true,[]);
var daReference = new SubtitleTrack(Language.Danish, dialogue, "Undertekstfil");
var viShared = Shift(Language.Vietnamese, 1, 0) with {
    Cues = dialogue.Select(c => c with { Text = "Lời thoại" }).ToArray()
};
var daFit = identity with { Rate = .99994, Offset = .4 };
var shared = Synchronizer.MatchTimeline(viShared, daReference, daFit, duration, default, allowRetiming: false);
Assert(shared is { Reliable: true, TimingReference: var language } && language == Language.Danish &&
    shared.At(200) == daFit.At(200) && shared.At(3700) == daFit.At(3700),
    "aligned Danish and Vietnamese tracks share the precise Danish timing correction");
var viDifferentClock = Shift(Language.Vietnamese, 1.001, 3.6);
var match = Synchronizer.MatchTimeline(viDifferentClock, daReference, daFit, duration, default, allowRetiming: true);
Assert(match is { Reliable: true } && Math.Abs(match.At(200) - daFit.At(203.8)) < .25 &&
    Math.Abs(match.At(3750) - daFit.At(3757.35)) < .25 &&
    Synchronizer.MatchTimeline(viDifferentClock, daReference, daFit, duration, default, allowRetiming: false) == null,
    "manual Danish reference corrects a different clock with offset and drift");
Assert(Synchronizer.MatchTimeline(missingScene, daReference, daFit, duration, default, allowRetiming: true) == null,
    "manual Danish reference rejects a Vietnamese track with missing scenes");
var correctTiming = Synchronizer.CheckTimeline(Shift(Language.English, 1, 0), identity, windows, duration, default);
var lateTiming = Synchronizer.CheckTimeline(Shift(Language.Danish, 1, -6), identity, windows, duration, default);
Assert(correctTiming is { Reliable: true, Matches: 9 } && !lateTiming.Reliable &&
    !Synchronizer.CheckTimeline(daReference, identity, [], duration, default).Reliable,
    "reference comparison recommends the current good clock and rejects a shifted clock and missing speech");
var timingCaptions = new SubtitleTrack(Language.Danish,
    [new(4,7,"[Musik spiller]"), new(24,30,"♫ Titelmelodi ♫"), new(80,83,"Første replik"),
     new(299,303,"- Replik ved midten"), new(480,484,"(døren lukker)\nSidste replik"),
     new(485,490,"Oversat af Testholdet"), new(491,580,"♪ Slutmusik ♪"), new(590,596,"Tekster af: Testholdet")], "test");
var previewChoices = Subtitles.PreviewChoices([(timingCaptions, identity with { Offset = 1.5 })], 600);
var previewStarts = previewChoices.Select(scenes => scenes[0].Start);
Assert(previewStarts.SequenceEqual([79.5, 293.5, 457.5]) && Subtitles.PreviewClipSeconds == 30,
    "thirty-second timing previews follow actual subtitle dialogue and skip marked music and credits");
Assert(previewChoices[2][0].FrameTime is > 481 and < 486 &&
    Subtitles.HasDialogue("[Døren lukker] Det er her. [De går ind]"),
    "last preview still is centred on dialogue and recognises speech between sound descriptions");
Assert(Subtitles.PreviewChoices([(timingCaptions, identity)], 18).All(scenes => scenes[0].Start == 0),
    "a short video starts every preview within its duration");
var tracks=Language.Both.Select(l=>(new SubtitleTrack(l,lines,"test"),identity)).ToList();
var standard=Subtitles.Serialize(tracks,120);
Assert(standard.Contains("Style: Dansk,Arial,60")&&standard.Contains(",8,106,106,52,1")&&standard.Contains(",2,106,106,52,1"),"original Avatar layout");
var styled=Subtitles.Serialize(tracks,120,76,new(800,850,1040,110),new("black","yellow","white"));
Assert(styled.Contains("Style: Dansk,Arial,76,&H009BEAFF") && styled.Contains(",3,4,0,8,") && styled.Contains(@"{\an2\pos(800,850)}") &&
    styled.Contains(@"{\an8\pos(1040,110)}"),"selected size, black box, colour and independent positions");
var danish = Subtitles.Serialize(tracks,120,72,new(800,110),new("black","ice"),SubtitleMode.Danish,translationSeconds:123);
Assert(danish.Contains("Title: Dansk (DualSub)") && danish.Contains("Style: Dansk,Arial,72,&H00FFEAC1") &&
    danish.Contains(@"{\an2\pos(960,1028)}") &&
    danish.Split('\n').Where(row => row.StartsWith("Dialogue:")).All(row => row.Contains(",Dansk,")),
    "Danish output contains only Danish at the bottom");
var dir=Directory.CreateTempSubdirectory("dualsub-test-");
try
{
    var movie=Path.Combine(dir.FullName,"Film.mkv");
    var manual=Path.Combine(dir.FullName,"Film.mul.Dansk og vietnamesisk.ass");
    File.WriteAllText(manual,"Original");
    var output=Subtitles.Save(movie,standard);
    Assert(output!=manual && File.ReadAllText(manual)=="Original","manual ASS stays intact");
    Assert(Subtitles.Save(movie,styled)==output && File.ReadAllText(output)==styled,"atomic revision of owned file");
    Assert(Subtitles.ReadLayout(movie)==new SubtitleLayout(76,new(800,850,1040,110),new("black","yellow","white")) &&
        Subtitles.PublishedTitle(output)==Subtitles.SyncedTitle,"auto-save remembers the verified layout and advertises the written track");
    string solo = Subtitles.Save(movie,danish,SubtitleMode.Danish);
    Assert(solo.EndsWith(".dan.Dansk (DualSub).ass") && File.ReadAllText(output)==styled &&
        Subtitles.ReadLayout(movie,SubtitleMode.Danish)==new SubtitleLayout(72,new(Dy:1028),new("black","ice")),
        "Danish sidecar and saved layout coexist with previous dual tracks");
    Assert(Subtitles.ReadTranslationInfo(movie,SubtitleMode.Danish) is (123,0,null,[null]) &&
        Subtitles.ReadTranslationInfo(movie,SubtitleMode.Dual)==(null,0,null,null),
        "saved translation time belongs to the matching output and older ASS remains readable");
    var partialDanish = Subtitles.Serialize(tracks, 120, mode: SubtitleMode.Danish, translationSeconds: 123, unreviewedCues: 5);
    Subtitles.Save(movie, partialDanish, SubtitleMode.Danish);
    Assert(Subtitles.ReadTranslationInfo(movie, SubtitleMode.Danish) is (123,5,null,[null]),
        "the proofreading notice survives reading the saved subtitle");
    var spend = new ApiSpend(.016135m, 12, 1);
    partialDanish = Subtitles.Serialize(tracks, 120, mode: SubtitleMode.Danish, translationSeconds: 123, unreviewedCues: 5,
        spend: spend, models: ["gpt-5.6-luna", "Index-Translate-9B:Q8_0", null]);
    Subtitles.Save(movie, partialDanish, SubtitleMode.Danish);
    var info = Subtitles.ReadTranslationInfo(movie, SubtitleMode.Danish);
    Assert(info is (123,5,_,["gpt-5.6-luna","Index-Translate-9B:Q8_0",null]) && info.Spend == spend,
        "model history survives publishing along with time, price and proofreading metadata");
    Assert(Subtitles.Save(movie, danish, SubtitleMode.Danish, keepPrevious: true) == solo &&
        File.ReadAllText(solo) == danish && File.ReadAllText(solo + ".previous") == partialDanish,
        "a completed retranslation keeps the previous Danish subtitle as a backup");
    File.AppendAllText(output,"edited");
    try { Subtitles.Save(movie,standard); throw new Exception("overwrote edited track"); }
    catch(UserMessage) { Assert(File.ReadAllText(output).EndsWith("edited"),"edited output is protected"); }
    Assert(Subtitles.ReadLayout(movie)==null,"externally edited layout is ignored");
}
finally { foreach(var file in dir.GetFiles())file.Delete();dir.Delete(); }

await TranslationChecks.Run();
await ProviderStatusChecks.Run();

var usageFolder = Directory.CreateTempSubdirectory("dualsub-usage-");
try
{
    var history = new ApiUsageHistory(usageFolder.FullName);
    var november = new DateTimeOffset(2026, 11, 30, 23, 59, 30, TimeSpan.FromHours(1));
    var december = november.AddMinutes(1);
    Assert(history.Snapshot(november).Since == null, "usage starts on the first API request");
    history.Record(.028m, november);
    history.Record(null, november);
    history.Record(.56m, december);
    var reopened = new ApiUsageHistory(usageFolder.FullName);
    var summary = reopened.Snapshot(december);
    Assert(summary.Total == new ApiSpend(.588m, 2, 1) && summary.ThisMonth == new ApiSpend(.56m, 1, 0)
        && summary.Since == november && !summary.PendingSave, "total, monthly rollover, reported and unknown usage survive restart");
    Assert(reopened.Snapshot(november).ThisMonth == new ApiSpend(.028m, 1, 1), "previous month's usage remains in the file");
}
finally { usageFolder.Delete(recursive: true); }
