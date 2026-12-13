using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.DualSub;

internal static class TranslationChecks
{
    private sealed class MockChat(ModelConnection expected, string? source = null,
        Func<int, int, int, string>? corrections = null, string? effort = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<(int FirstId, bool Proofreading)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Check(request.RequestUri == expected.Endpoint && request.Headers.Authorization?.Parameter == expected.Key, "wrong endpoint or credential");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = body.RootElement;
            Check(root.GetProperty("model").GetString() == expected.Model, "wrong model");
            if (expected.Ollama)
                Check(root.GetProperty("format").GetProperty("type").GetString()=="object" && !root.GetProperty("stream").GetBoolean(),"Ollama format");
            else
                Check(root.GetProperty("response_format").GetProperty("json_schema").GetProperty("strict").GetBoolean() && !root.GetProperty("store").GetBoolean(),"Chat Completions format");
            if (effort != null)
                Check(root.GetProperty("reasoning_effort").GetString() == effort &&
                    root.GetProperty("service_tier").GetString() == "default" && !root.TryGetProperty("temperature", out _),
                    "wrong preset reasoning or pricing parameters");
            using var data = JsonDocument.Parse(root.GetProperty("messages")[1].GetProperty("content").GetString()!);
            var input = data.RootElement;
            var schema = expected.Ollama ? root.GetProperty("format")
                : root.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema");
            bool proofreading = schema.GetProperty("properties").TryGetProperty("edits", out _);
            int first = input.GetProperty("cues")[0].GetProperty("id").GetInt32();
            Requests.Add((first, proofreading));
            if (proofreading)
            {
                Check(input.GetProperty("sourceLanguage").GetString() == (source ?? "en") &&
                    input.GetProperty("cues")[0].GetProperty("source").GetString()!.Length > 0 &&
                    input.GetProperty("cues")[0].GetProperty("draft").GetProperty("da").GetString() == "Jeg passer på dig.",
                    "correction was not grounded in source and draft");
                return Reply(corrections?.Invoke(first, input.GetProperty("cues").GetArrayLength(), Calls) ?? """{"edits":[]}""");
            }
            Check(source == null ? !input.TryGetProperty("sourceLanguage", out _) :
                input.GetProperty("sourceLanguage").GetString() == source, "wrong source language");
            var targets = input.GetProperty("targets").EnumerateArray().Select(t => t.GetString()).ToArray();
            var cues=data.RootElement.GetProperty("cues").EnumerateArray();
            var rows = cues.Select(c => {
                Check(c.TryGetProperty(source == null ? "en" : "text", out _), "wrong source text field");
                var row = new Dictionary<string, object> { ["id"] = c.GetProperty("id").GetInt32() };
                if (targets.Contains("da")) row["da"] = "Jeg passer på dig.";
                if (targets.Contains("vi")) row["vi"] = "Có tôi ở đây rồi.";
                return row;
            }).ToArray();
            return Reply(JsonSerializer.Serialize(new { rows }));
        }

        private HttpResponseMessage Reply(string content)
        {
            object body = expected.Ollama ? new { message = new { content } }
                : effort == null || Calls == 3 ? new { choices = new[] { new { message = new { content } } } }
                : new { choices = new[] { new { message = new { content } } }, service_tier = "default",
                    usage = new { prompt_tokens = 1024, completion_tokens = 80,
                        prompt_tokens_details = new { cached_tokens = 600, cache_write_tokens = 200 },
                        completion_tokens_details = new { reasoning_tokens = 20 } } };
            string response=JsonSerializer.Serialize(body);
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(response,Encoding.UTF8,"application/json")};
        }
    }

    public static async Task Run()
    {
        var cache = Directory.CreateTempSubdirectory("dualsub-translations-");
        try
        {
            var profiles = new[] {
                (Id:"pc", Url:"http://computer.local:11434", Protocol:"ollama", Endpoint:"http://computer.local:11434/api/chat"),
                (Id:"pc", Url:"http://computer.local:1234/v1", Protocol:"compatible", Endpoint:"http://computer.local:1234/v1/chat/completions"),
                (Id:"server", Url:"http://nas.local:11434", Protocol:"ollama", Endpoint:"http://nas.local:11434/api/chat"),
                (Id:"openai", Url:Providers.OpenAIBase, Protocol:"compatible", Endpoint:"https://api.openai.com/v1/chat/completions")
            };
            var source = new SubtitleTrack(Language.English, Enumerable.Range(0,24).Select(i=>new Cue(i*3,i*3+2,"I've got your back.")).ToList(),"fixture");
            foreach (var p in profiles)
            {
                var profile=new TranslationProfile().With(p.Id,new(p.Url,"fixture",p.Id+"-fixture",p.Protocol));
                var connection=profile.Connect(p.Id) ?? throw new Exception("missing connection");
                Check(connection.Endpoint.AbsoluteUri==p.Endpoint,"wrong route");
                var handler = new MockChat(connection);
                using var translator = new Translator(connection,cache.FullName,handler);
                List<TranslationProgress> progress=[];
                var result=await translator.Produce("Testfilm",source,Language.Both,progress.Add,default);
                var tracks=result.Tracks;
                Check(progress.Select(s => (s.Part, s.Total, s.Proofreading)).SequenceEqual(
                    [(1,2,false),(1,2,true),(2,2,false),(2,2,true)]) && handler.Calls==4 &&
                    result.UnreviewedCues==0 && tracks.Count==2 && tracks[1].Cues[23].End==71 && tracks[1].Cues[0].Text=="Có tôi ở đây rồi.","batching or timing");
                Check(progress.Take(2).All(s => s.RemainingSeconds == null) &&
                    progress.Skip(2).All(s => s.RemainingSeconds > 0), "estimate needs a measured draft and review");
                progress.Clear();
                await translator.Produce("Testfilm",source,Language.Both,progress.Add,default);
                Check(handler.Calls==4,"cached batch billed twice");
                Check(progress.All(s => s.RemainingSeconds == null), "cached batches distorted the estimate");
                Console.WriteLine("OK "+p.Id+" "+p.Protocol+" route, credentials, estimate, original timing and both caches");
            }
            var original = new TranslationProfile().With("pc",new("http://computer.local:11434","model","first-key","ollama"));
            var simplified = Language.FromTag("chi", "Simplified Chinese") ?? throw new Exception("Missing source");
            Check(simplified.Code == "zh-Hans" && Language.FromTag("chi", "Traditional Chinese")?.Code == "zh-Hant" &&
                Language.FromTag("fr-FR")?.Code == "fr" && Language.FromTag("und") == null, "text language detection");
            var chinese = new SubtitleTrack(simplified, [new(3, 5, "我会一直在你身边。")], "fixture");
            var cnConnection = original.Connect("pc")!;
            var cnHandler = new MockChat(cnConnection, "zh-Hans");
            using (var translator = new Translator(cnConnection, cache.FullName, cnHandler))
            {
                var result = await translator.Produce("Afsnit", chinese, [Language.Danish], _ => {}, default);
                Check(result.Tracks.Single().Source == "Oversat fra forenklet kinesisk" && result.Tracks[0].Cues[0] == new Cue(3,5,"Jeg passer på dig."),
                    "translation of only the missing language");
            }
            Check(cnHandler.Calls == 2, "Chinese source batching and proofreading");
            Console.WriteLine("OK embedded Chinese variants, other tagged languages and Chinese to Danish only");
            await LanguageRepair(cache.FullName);
            await OpenAiPresets(cache.FullName, source);
            await Interrupted(cache.FullName, cnConnection, source);
            await IncompleteProofreading(cache.FullName, cnConnection, source);
            Check(original.With("pc",new(null,"new-model",null,null)).Key=="first-key","existing credential lost");
            Check(original.With("pc",new("http://nas.local:11434",null,null,null)).Key=="","key followed a changed host");
            Check(original.With("pc",new(null,null,"",null)).Key=="","key removal");
            Check(new TranslationProfile{Model="model"}.Connect("openai")==null, "cloud with no key");
            try { original.With("openai",new("https://other.example/v1",null,null,null)); throw new Exception("cloud host was writable"); }
            catch(UserMessage) {}
            Console.WriteLine("OK independent credentials, host changes, removal and fixed official OpenAI host");
        }
        finally { cache.Delete(recursive:true); }
    }

    private static async Task OpenAiPresets(string cache, SubtitleTrack source)
    {
        var profile = new TranslationProfile { Address = "https://unused.invalid/v1", Key = "fixture-key" };
        foreach (var (id, model, effort, charge) in new[] {
            ("openai-luna", "gpt-5.6-luna", "none", .0002028m),
            ("openai-sol", "gpt-6.2-sol", "low", .001808m)
        })
        {
            Check(new TranslationProfile().Connect(id) == null, "paid preset configured without a key");
            var connection = profile.Connect(id) ?? throw new Exception("missing preset connection");
            Check(connection.Model == model && connection.Key == profile.Key &&
                connection.Endpoint.AbsoluteUri == Providers.OpenAIBase + "/chat/completions", "wrong preset connection");
            var handler = new MockChat(connection, effort: effort);
            var spend = new ApiSpend(0, 0, 0);
            using var translator = new Translator(connection, cache, handler, price => spend = spend.Add(price));
            await translator.Produce("OpenAI trial", source, [Language.Danish], _ => { }, default);
            Check(spend == new ApiSpend(3 * charge, 3, 1) && handler.Calls == 4,
                "reported cost must cover draft and correction, with missing usage marked");
            await translator.Produce("OpenAI trial", source, [Language.Danish], _ => { }, default);
            Check(spend == new ApiSpend(3 * charge, 3, 1) && handler.Calls == 4, "cached output changed cost");
            var video = Path.Combine(cache, "preset.mkv");
            File.WriteAllText(video, "fixture");
            var item = Guid.NewGuid();
            var checkpoint = new SavedTranslation(id, "en", SavedTranslation.ForVideo(video), "da", Guid.NewGuid(),
                Fresh: false, Track: null, Seconds: 1, Spend: spend);
            var store = new TranslationResumeStore(cache);
            store.Save(item, SubtitleMode.Danish, checkpoint);
            Check(store.Read(item, SubtitleMode.Danish, video) == checkpoint, "cost must survive resuming a preset");
            store.Clear(item, SubtitleMode.Danish);
        }
        Console.WriteLine("OK OpenAI presets, shared credential, draft and proofreading usage, missing usage and resume");
    }

    private sealed class GuardChat(Func<int, JsonElement, bool, string> reply) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = body.RootElement;
            Check(!root.GetProperty("think").GetBoolean(), "Index should run without thinking");
            var message = root.GetProperty("messages")[1].GetProperty("content").GetString()!;
            Check(message.Contains("韓立") && message.Contains("我們"), "the model did not receive readable source characters");
            var properties = root.GetProperty("format").GetProperty("properties");
            bool review = properties.TryGetProperty("edits", out _);
            if (review) Check(message.Contains("Tôi đã nói với bạn."), "the review did not receive Vietnamese accents");
            using var input = JsonDocument.Parse(message);
            if (!review)
            {
                var ids = input.RootElement.GetProperty("cues").EnumerateArray().Select(cue => cue.GetProperty("id").GetInt32()).ToArray();
                var rows = properties.GetProperty("rows");
                var allowed = rows.GetProperty("items").GetProperty("properties").GetProperty("id").GetProperty("enum");
                Check(rows.GetProperty("minItems").GetInt32() == ids.Length && rows.GetProperty("maxItems").GetInt32() == ids.Length &&
                    allowed.EnumerateArray().Select(value => value.GetInt32()).SequenceEqual(ids),
                    "Ollama can return rows that belong to the context");
            }
            var content = reply(++Calls, input.RootElement, review);
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(JsonSerializer.Serialize(new { message = new { content } }), Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task LanguageRepair(string cache)
    {
        Check(!TranslationLanguage.IsClearlyWrong("Hàn Lập! Hàn Lập!", "da") &&
            !TranslationLanguage.IsClearlyWrong("Han Li! Han Li!", "vi") &&
            !TranslationLanguage.IsClearlyWrong("Læg mærke til tegnet 立.", "da"),
            "names and an explanation of a character must survive the language check");
        Check(TranslationLanguage.IsClearlyWrong("Sáu giờ sáng? Bạn chắc đang đùa tôi đấy à.", "da") &&
            TranslationLanguage.IsClearlyWrong("Jeg har ikke set dig.", "vi") &&
            TranslationLanguage.IsClearlyWrong("Where are you going?", "da") &&
            TranslationLanguage.IsClearlyWrong("我們必須離開。", "vi"), "wrong language was accepted");

        var source = new SubtitleTrack(Language.FromTag("zh-Hant")!, [
            new(0, 2, "韓立回來了。"), new(2, 4, "我們什麼時候走？"), new(4, 6, "我已經告訴你了。")
        ], "fixture");
        var connection = new ModelConnection("pc", new("http://computer.local:11434/api/chat"),
            "hf.co/IndexTeam/Index-Translate-9B-GGUF:Q5_K_M", "", true);
        var handler = new GuardChat((call, input, review) =>
        {
            var ids = input.GetProperty("cues").EnumerateArray().Select(cue => cue.GetProperty("id").GetInt32());
            var targets = input.GetProperty("targets").EnumerateArray().Select(value => value.GetString());
            switch (call)
            {
                case 1:
                    Check(!review && ids.SequenceEqual([0, 1, 2]) && targets.SequenceEqual(["da", "vi"]), "expected both original tracks");
                    return """
                        {"rows":[{"id":0,"da":"Han Li er kommet tilbage.","vi":"Hàn Lập đã về."},
                        {"id":1,"da":"Khi nào chúng ta đi?","vi":"Khi nào chúng ta đi?"},
                        {"id":2,"da":"Det har jeg allerede sagt.","vi":"Det har jeg allerede sagt."}]}
                        """;
                case 2:
                    Check(!review && ids.SequenceEqual([1]) && targets.SequenceEqual(["da"]) &&
                        input.GetProperty("sceneContext").GetArrayLength() == 2, "Danish repair changed valid cues or lost context");
                    return """{"rows":[{"id":1,"da":"Hvornår tager vi af sted?"}]}""";
                case 3:
                    Check(!review && ids.SequenceEqual([2]) && targets.SequenceEqual(["vi"]), "Vietnamese repair sent the wrong cue");
                    return """{"rows":[{"id":2,"vi":"Tôi đã nói với bạn."}]}""";
                case 4:
                case 5:
                    Check(review, "expected review after language repair");
                    return """{"edits":[{"id":0,"language":"da","text":"Cô ấy đã nói với tôi."}]}""";
                case 6:
                    Check(review, "completed translations should be reused");
                    return """{"edits":[]}""";
                default: throw new InvalidOperationException("Unexpected model call.");
            }
        });
        using var translator = new Translator(connection, cache, handler);
        var result = await translator.Produce("Navneprøve", source, Language.Both, _ => {}, default);
        Check(result.UnreviewedCues == 3 && result.Tracks[0].Cues[0].Text == "Han Li er kommet tilbage." &&
            result.Tracks[0].Cues[1] == new Cue(2, 4, "Hvornår tager vi af sted?") &&
            result.Tracks[1].Cues[2] == new Cue(4, 6, "Tôi đã nói với bạn."),
            "invalid proofreading overwrote a valid track or a repair changed timing");
        var resumed = await translator.Produce("Navneprøve", source, Language.Both, _ => {}, default);
        Check(resumed.UnreviewedCues == 0 && handler.Calls == 6, "validated repairs should survive the next run");

        var failing = new GuardChat((_, _, _) => """{"rows":[{"id":0,"da":"Hàn Lập đã nói với chúng tôi."}]}""");
        using var blocked = new Translator(connection, cache, failing);
        var single = source with { Cues = [new(0, 2, "韓立告訴了我們。")] };
        try
        {
            await blocked.Produce("Sprogfejl", single, [Language.Danish], _ => {}, default);
            throw new Exception("a persistent wrong-language result was accepted");
        }
        catch (UserMessage e)
        {
            Check(e.Message.Contains("forkert sprog") && failing.Calls == 3, "wrong-language retry was not bounded");
        }
        Console.WriteLine("OK readable Chinese and Vietnamese, isolated language retries, preservation of names and timing, and safe proofreading");
    }

    private static async Task Interrupted(string cache, ModelConnection connection, SubtitleTrack source)
    {
        var video = Path.Combine(cache, "fixture.mkv");
        File.WriteAllText(video, "Video");
        var id = Guid.NewGuid();
        var saved = new SavedTranslation(connection.Id, source.Language.Code, SavedTranslation.ForVideo(video),
            "da,vi", Guid.NewGuid(), Fresh: false, SavedTranslation.ForTrack(source), 17);
        var store = new TranslationResumeStore(cache);
        store.Save(id, SubtitleMode.Dual, saved);
        Check(new TranslationResumeStore(cache).Read(id, SubtitleMode.Dual, video) == saved, "restart point was not durable");
        Check(store.Read(id, SubtitleMode.Danish, video) == null, "resume reused the wrong subtitle mode");

        var first = new MockChat(connection, corrections: (start, _, _) => start == 0
            ? """{"edits":[{"id":0,"language":"da","text":"Jeg har din ryg."}]}"""
            : throw new HttpRequestException("Fixture disconnected at second correction"));
        using (var translator = new Translator(connection, cache, first))
        {
            try
            {
                await translator.Produce("Resume trial", source, Language.Both, _ => {}, default, store.Batches(saved));
                throw new InvalidOperationException("test job should pause for retry");
            }
            catch (UserMessage e) { Check(e.Message.Contains("Korrekturen blev afbrudt"), "failure reason"); }
        }
        Check(first.Requests.SequenceEqual([(0,false),(0,true),(20,false),(20,true)]), "first attempt phases");
        var resumedConnection = connection with { Id = "server", Model = "second-model", Endpoint = new("http://nas.local:11434/api/chat") };
        var second = new MockChat(resumedConnection, corrections: (_, _, attempt) => attempt == 1
            ? """{"edits":[{"id":21,"language":"da","text":"Duplikat."},{"id":21,"language":"da","text":"Ugyldig."}]}"""
            : """{"edits":[{"id":23,"language":"vi","text":"Tôi sẽ bảo vệ bạn."}]}""");
        using (var translator = new Translator(resumedConnection, cache, second))
        {
            var checkpoint = new TranslationResumeStore(cache).Read(id, SubtitleMode.Dual, video)!;
            var resumed = await translator.Produce("Resume trial", source, Language.Both, _ => {}, default, store.Batches(checkpoint));
            var output = resumed.Tracks;
            Check(resumed.Models.SequenceEqual(new[] { connection.Model, resumedConnection.Model }.Order(StringComparer.Ordinal)),
                "a provider switch must retain models from reused and newly completed groups");
            Check(output[0].Cues[0] == source.Cues[0] with { Text = "Jeg har din ryg." } &&
                output[0].Cues[21].Text == "Jeg passer på dig." &&
                output[1].Cues[23] == source.Cues[23] with { Text = "Tôi sẽ bảo vệ bạn." },
                "edits were lost, applied to the wrong cue, or changed timing");
        }
        Check(second.Requests.SequenceEqual([(20,true),(20,true)]), "switching providers repeated completed work");

        var fresh = new MockChat(connection);
        using (var translator = new Translator(connection, cache, fresh))
        {
            var restarted = await translator.Produce("Resume trial", source, Language.Both, _ => {}, default,
                store.Batches(saved with { Run = Guid.NewGuid(), Fresh = true }));
            var output = restarted.Tracks;
            Check(restarted.Models.SequenceEqual([connection.Model]), "starting over retained a previous model");
            Check(output[0].Cues[0].Text == "Jeg passer på dig.", "starting over reused a saved edit");
        }
        Check(fresh.Requests.SequenceEqual([(0,false),(0,true),(20,false),(20,true)]), "starting over reused old drafts");

        File.AppendAllText(video, " replacement");
        Check(store.Read(id, SubtitleMode.Dual, video) == null, "resumed against changed media");
        store.Clear(id, SubtitleMode.Dual);
        Check(!Directory.EnumerateFiles(Path.Combine(cache, "DualSub", "resumes-v1")).Any(), "restart point was not cleared");
        Console.WriteLine("OK provider switch reuses draft and corrected batches, fresh start bypasses them, duplicate edits and changed video rejected");
    }

    private static async Task IncompleteProofreading(string cache, ModelConnection connection, SubtitleTrack source)
    {
        var batches = new TranslationBatches(Path.Combine(cache, "proofreading-retry"), ReuseShared: false);
        var first = new MockChat(connection, corrections: (start, size, _) =>
        {
            if (size > 5) return """{"edits":[""";
            return start switch
            {
                0 => """{"edits":[{"id":4,"language":"da","text":"Jeg støtter dig."}]}""",
                5 => """{"edits":[{"id":5,"language":"da","text":"Må ikke anvendes."},{"id":4,"language":"da","text":"Uden for gruppen."}]}""",
                10 => """{"edits":[{"id":11,"language":"vi","text":"Tôi sẽ bảo vệ bạn."}]}""",
                _ => """{"edits":[]}"""
            };
        });
        using (var translator = new Translator(connection, cache, first))
        {
            var result = await translator.Produce("Korrekturprøve", source, Language.Both, _ => {}, default, batches);
            Check(result.UnreviewedCues == 5 && result.Tracks[0].Cues.Count == source.Cues.Count,
                "an invalid correction must leave every translated cue available and report the affected range");
            Check(result.Tracks[0].Cues[4] == source.Cues[4] with { Text = "Jeg støtter dig." } &&
                result.Tracks[0].Cues[5].Text == "Jeg passer på dig." &&
                result.Tracks[1].Cues[11] == source.Cues[11] with { Text = "Tôi sẽ bảo vệ bạn." },
                "smaller groups changed timing or applied an invalid edit");
        }
        Check(first.Requests.SequenceEqual([(0,false),(0,true),(0,true),(5,true),(10,true),(15,true),(20,false),(20,true)]),
            "the invalid batch was not retried in smaller groups");

        var retry = new MockChat(connection, corrections: (start, size, _) =>
        {
            Check(start == 5 && size == 5, "an already reviewed group was sent again");
            return """{"edits":[{"id":5,"language":"da","text":"Du kan regne med mig."}]}""";
        });
        using (var translator = new Translator(connection, cache, retry))
        {
            var result = await translator.Produce("Korrekturprøve", source, Language.Both, _ => {}, default, batches);
            Check(retry.Calls == 1 && result.UnreviewedCues == 0 &&
                result.Tracks[0].Cues[4].Text == "Jeg støtter dig." && result.Tracks[0].Cues[5].Text == "Du kan regne med mig.",
                "a valid retry must reuse all completed groups and clear the warning");
        }
        Console.WriteLine("OK incomplete proofreading retries smaller groups, preserves timing and reports retained drafts");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}
