using System.Buffers.Binary;
using System.IO;
using System.Text;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using ManagedBass;
using ManagedBass.Mix;

internal static class U1Checks
{
    static void Assert(bool ok,string what) { if (!ok) throw new InvalidOperationException(what); }
    internal static async Task Run()
    {
        string dir = Directory.CreateTempSubdirectory("PT-U1-").FullName;
        try
        {
            TestAudio(dir);
            await TestAudioAudit(dir);
            TestLyrics(dir);
            await TestMerge(dir);
        }
        finally { Directory.Delete(dir,true); }
    }

    static async Task TestAudioAudit(string dir)
    {
        static int Rate(object dsp, string field) => (int)dsp.GetType().GetField(field,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(dsp)!;
        var eq = new AudioEqualizerDsp();
        eq.Configure(true, Enumerable.Repeat(3d, 10).ToArray(), 8000);
        var space = new AudioSpatialDsp();
        space.Prepare(8000);
        space.Configure(SpatialAudioMode.Off, .7, .7, true, 8000);
        Assert(Rate(eq, "_sampleRate") == 8000 && Rate(space, "_sampleRate") == 8000 &&
            Rate(space, "_bufferSampleRate") == 8000, "8 kHz setup");
        foreach (var bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            float[] broken = [bad, bad];
            eq.ProcessStereoFloatSpan(broken);
            float[] good = Enumerable.Range(0, 512).Select(i => .25f * (float)Math.Sin(i * .19)).ToArray();
            eq.ProcessStereoFloatSpan(good);
            Assert(broken.All(float.IsFinite) && good.All(float.IsFinite) && good.Max() > .01, "EQ recovery");
            space.ProcessStereoFloatSpan(good);
            Assert(good.All(float.IsFinite) && Rate(space, "_bufferSampleRate") == 8000, "8 kHz processing");
        }
        var a = new TrackItem { Id = 1, CloudOwnerId = 2, CloudSongId = 3 };
        var b = new TrackItem { Id = 1, CloudOwnerId = 2, CloudSongId = 4 };
        Assert(!BassGaplessEngine.SameTrack(a,b), "cloud song");
        b.CloudSongId = 3;
        Assert(BassGaplessEngine.SameTrack(a,b), "same song");
        b.CloudOwnerId = 5;
        Assert(!BassGaplessEngine.SameTrack(a,b), "cloud owner");
        using var files = new PlaybackTempFiles(dir);
        using var body = new System.Net.Http.ByteArrayContent(new byte[2048]);
        string path = (await files.WriteAsync(body, ".mp3", default))!;
        using (File.OpenRead(path)) files.Release(path);
        Assert(File.Exists(path), "locked temporary file");
        var next = await files.WriteAsync(body, ".mp3", default);
        Assert(!File.Exists(path) && File.Exists(next), "retry only released streams");
        files.Release(next);
        Console.WriteLine("PASS audio audit: nonfinite recovery, 8 kHz, cloud identity and locked file retry");
    }

    static void TestAudio(string dir)
    {
        var bad=new ListeningProfile { Bands=[-34,35,double.NaN],Depth=double.PositiveInfinity }.Normalized();
        Assert(bad.Bands.Length==10 && bad.Bands[0]==-12 && bad.Bands[1]==12 && bad.Bands[2]==0 && bad.Depth==.7,"settings guard");
        foreach(int rate in new[]{44100,48000,96000,192000})
        {
            var processor=new MixerEffects(rate,new()) {Volume=1};
            float[] block=new float[1024];
            void Tone(double a,int n=0)
            {
                for(int i=0;i<512;i++)
                    block[2*i]=block[2*i+1]=(float)(a*Math.Sin(2*Math.PI*1000*(512*n+i)/rate));
            }
            Tone(.6);
            float[] copy=block.ToArray();
            processor.Process(block);
            Assert(copy.SequenceEqual(block),"exact dry");
            processor.Volume=.25f; processor.Process(block);
            Assert(copy.Select(v=>v*.25f).SequenceEqual(block),"volume");
            processor.Volume=1;
            double Level(double amp,ListeningProfile profile)
            {
                var engine=new MixerEffects(rate,profile) {Volume=1};
                double power=0;
                int count=rate*5/512;
                for(int n=0;n<count;n++)
                {
                    Tone(amp,n); engine.Process(block);
                    if(n>=count-15) foreach(var v in block) power+=v*v;
                }
                return Math.Sqrt(power/(15*block.Length));
            }
            double quiet=Level(.05,new(){Normalize=true}),loud=Level(.88,new(){Normalize=true});
            double eq=Level(.04,new(){Equalizer=true,Bands=Enumerable.Repeat(6d,10).ToArray()});
            Console.WriteLine($"DSP {rate} Hz RMS quiet .0354 -> {quiet:F4}, loud .6223 -> {loud:F4}, EQ .0283 -> {eq:F4}");
            Assert(quiet>.036 && loud<.57 && eq>.030,"gain direction");
            foreach(var mode in Enum.GetValues<SpatialAudioMode>())
            {
                processor.Configure(new(){ Space=mode,Equalizer=true,Normalize=true,Bands=Enumerable.Repeat(12d,10).ToArray()});
                float peak=0;
                for(int n=0;n<100;n++)
                {
                    Tone(.99,n); block[80]=1;block[211]=-1;
                    processor.Process(block);
                    foreach(float v in block) peak=Math.Max(peak,Math.Abs(v));
                }
                Assert(peak is > .002f and <= 1,$"peak {peak} {mode}");
                processor.NewTrack();
                processor.Volume=0;Tone(.8);processor.Process(block);
                Assert(block.All(v=>v==0),"mute tail"); processor.Volume=1;
                processor.Reset(); processor.Process(block);
                Assert(block.All(v=>Math.Abs(v)<.000001), "seek tail");
            }
            processor.Configure(new());
            for(int n=0;n<50;n++){ Tone(.6); processor.Process(block); }
            Assert(block.SequenceEqual(copy),"dry after bypass");
        }
        string f=Path.Combine(dir,"probe.wav");
        using(var b=new BinaryWriter(File.Create(f)))
        {
            b.Write("RIFF"u8); b.Write(36+48000*4); b.Write("WAVEfmt "u8); b.Write(16);
            b.Write((short)1); b.Write((short)2); b.Write(48000); b.Write(192000); b.Write((short)4);
            b.Write((short)16); b.Write("data"u8); b.Write(48000*4);
            for(int i=0;i<48000;i++) { var v=(short)(8192*Math.Sin(2*Math.PI*i/48));b.Write(v);b.Write(v); }
        }
        Assert(Bass.Init(0,48000),"no sound BASS "+Bass.LastError);
        try
        {
            using (var sampler = new BassGaplessEngine())
            {
                var level = sampler.ScanLocalFileLoudness(f, 0);
                Assert(level is { Db: < 0, Peak: > .24 and < .26 }, "local gain");
                Assert(sampler.ScanLocalFileLoudness(f, 1) == null, "discard obsolete scan");
            }
            static SongLevel? Parse(string json)
            {
                using var doc=System.Text.Json.JsonDocument.Parse(json);
                return NeteaseApiClient.ReadLevel(doc.RootElement);
            }
            Assert(Parse("{}")==null && Parse("{\"gain\":0}")==null && Parse("{\"gain\":123}")==null &&
                Parse("{\"gain\":\"oops\"}")==null, "invalid gain ignored");
            var check = new MixerEffects(48000,new(){Normalize=true});
            check.NewTrack(Parse("{\"gain\":3,\"peak\":1}"));
            check.GetLevel(out double? db,out string? source);
            Assert(source=="平台" && db is < -.99 and > -1.02,"peak protection");
            check.NewTrack(Parse("{\"gain\":-9}"));
            check.GetLevel(out db, out source);
            Assert(source=="平台" && Math.Abs(db.GetValueOrDefault()+6.5)<.001,"no carry-over");
            check.NewTrack();
            check.GetLevel(out _,out source);
            Assert(source=="实时","clear stale gain");
            Console.WriteLine("PASS platform gain, peak ceiling, bad data fallback, local scan, stale scan and track change");
            int mix=BassMix.CreateMixerStream(48000,2,BassFlags.Float|BassFlags.Decode|BassFlags.MixerNonStop|BassFlags.MixerPositionEx);
            var fx=new MixerEffects(48000,new()) {Volume=.5f};
            Assert(Bass.ChannelSetDSP(mix,fx.Callback,IntPtr.Zero,10)!=0,"set dsp");
            int track=Bass.CreateStream(f,0,0,BassFlags.Decode|BassFlags.Float);
            Assert(BassMix.MixerAddChannel(mix,track,BassGaplessEngine.DecoderMixFlags),"mixer source "+Bass.LastError);
            var data=new float[4800];
            float Read()
            {
                Assert(Bass.ChannelGetData(mix,data,data.Length*4)==data.Length*4,"decode");
                return data.Max();
            }
            float before=Read();
            Assert(Math.Abs(before-.125)<.0005,$"callback volume {before}");
            fx.Configure(new(){Equalizer=true,Bands=Enumerable.Repeat(-9d,10).ToArray()});
            Read(); Assert(Read()<before*.7,"native EQ");
            fx.Volume=0;Assert(Read()==0,"native mute");
            Assert(Bass.ChannelLock(mix, true), "control lock");
        try
        {
            Assert((int)BassMix.ChannelFlags(track, 0, BassFlags.AutoFree) != -1 &&
                BassMix.MixerRemoveChannel(track) && Bass.StreamFree(track), "transfer ownership before manual free");
        }
        finally { Bass.ChannelLock(mix, false); }
        Bass.StreamFree(mix);
            GC.KeepAlive(fx);
        }
        finally { Bass.Free(); }
        Console.WriteLine("PASS native BASS stereo callback, 4 rates, gain/limiter, EQ, 3 spatial modes, mute, seek and bypass");
    }
    static void TestLyrics(string dir)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        const string text="[offset:+100]\n[00:01.00]<00:01.00>测试<00:01.45>用例<00:02.00>\n[00:01.00]translation\n[00:02.00]第二行";
        string path=Path.Combine(dir,"test.mp3"),side=Path.ChangeExtension(path,"lrc");
        File.WriteAllBytes(path,[]);
        foreach(var codec in new Encoding[]{new UTF8Encoding(false),new UTF8Encoding(true),Encoding.Unicode,Encoding.BigEndianUnicode,new UnicodeEncoding(false,false),new UnicodeEncoding(true,false),Encoding.GetEncoding(54936)})
        {
            File.WriteAllText(side,text,codec);
            var r=OfflineLyrics.Read(path,default,4000).Lines;
            Assert(r.Count==2 && r[0].Text=="测试用例" && r[0].Time.TotalMilliseconds==1100 && r[0].Words.Count==2 &&
                r[0].Words[1]==new LyricWord(2,2,1550,550) && r[0].Translation=="translation","LRC "+codec.WebName+" "+string.Join(",",r.Select(x=>$"{x.Time.TotalMilliseconds}/{x.Text}/{x.Translation}/{x.Words.Count}")));
        }
        File.Delete(side);
        byte[] body=[3,101,110,103,0,..Encoding.UTF8.GetBytes("[00:01.20]标签测试")];
        byte[] frame=[.."USLT"u8,0,0,0,(byte)body.Length,0,0,..body];
        File.WriteAllBytes(path,[.."ID3"u8,3,0,0,0,0,0,(byte)frame.Length,..frame,..new byte[256]]);
        Assert(OfflineLyrics.Read(path,default).Lines.Single().Text=="标签测试","USLT");
        Directory.CreateDirectory(Path.Combine(dir,"Lyrics"));
        File.WriteAllText(Path.Combine(dir,"Lyrics","test.lrc"),"[00:02.20]子目录");
        Assert(OfflineLyrics.Read(path,default).Lines.Single().Text=="子目录","subfolder");
        try { OfflineLyrics.Read(path,new(true));throw new Exception("missed cancellation"); } catch(OperationCanceledException) { }
        Console.WriteLine("PASS 7 LRC encoding/BOM combinations, offset, word times, translation, embedded USLT, folder priority and cancellation");
    }

    static async Task TestMerge(string dir)
    {
        var ne=MusicSource.Netease;var qq=MusicSource.QQ;
        Assert(PlaylistAddress.Parse("https://music.163.com/#/playlist?id=100&uid=5",qq)==new PlaylistAddress(ne,100),"Netease URL");
        Assert(PlaylistAddress.Parse("https://y.qq.com/n/ryqq/playlist/123",ne)==new PlaylistAddress(qq,123),"QQ URL");
        Assert(PlaylistAddress.Parse("123",qq)==new PlaylistAddress(qq,123),"numeric");
        foreach(var item in new[]{"-1","0","https://y.qq.com.example/playlist/1","https://music.163.com/song?id=12","file:///playlist/1","https://y.qq.com/playlist?id=1&id=2"})
            try { PlaylistAddress.Parse(item,ne);throw new Exception("invalid accepted"); } catch(FormatException){}
        var store=new DevicePlaylistStore(Path.Combine(dir,"mix.json"));
        var empty=await store.Load();
        var first=new TrackItem {Id=1,Name="A"};
        var second=new TrackItem {Id=1,Name="A",Source=qq,ExternalId="abc"};
        var other=new TrackItem {Id=2,Name="B",CloudOwnerId=4,CloudSongId=99};
        var plan=MixPlan.Prepare(empty,Guid.Empty,"list",[first,second,first,other],3,0);
        Assert(plan.Added==2 && plan.Skipped==1 && plan.Duplicates==1 && empty.Lists.Count==0,"preview");
        await store.Save(empty,plan.After);
        var next=MixPlan.Prepare(plan.After,plan.Target.Key,"",[first,new(){Id=33,Name="C"},second],0,0);
        Assert(next.Duplicates==2 && next.Added==1 && next.Target.Songs.Select(s=>s.Id).SequenceEqual(new long[]{1,1,33}),"append order");
        await store.Save(plan.After,next.After);
        try { await store.Save(plan.After,empty);throw new Exception("stale write accepted"); } catch(IOException){}
        await store.Save(next.After,plan.After);
        Assert((await new DevicePlaylistStore(Path.Combine(dir,"mix.json")).Load()).Lists.Single().Songs.Count==2,"undo persisted");
        Console.WriteLine("PASS link/ID validation, preview, dedup, distinct platforms, owner, order, save conflict, undo and reload");
    }
}
