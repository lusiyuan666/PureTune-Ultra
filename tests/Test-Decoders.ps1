# Requires Windows x64, PowerShell 7 and an FFmpeg build with the selected encoders.
[CmdletBinding()]
param([string] $FFmpeg='ffmpeg', [string] $Folder = [IO.Path]::GetTempPath(), [switch] $KeepArtifacts)
$ErrorActionPreference = 'Stop'
$exportFixtures = $KeepArtifacts -or $PSBoundParameters.ContainsKey('Folder')
& "$PSScriptRoot\Invoke-TestRun.ps1" -Suite PureTune-Decoders -Disposable -OutputDirectory $Folder -KeepArtifacts:$exportFixtures -Action {
param($run)
$diag = Join-Path $run ('Ultra-Audio-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $diag
$encoders = @{ aac='aac'; opus='libopus'; wma='wmav2'; mp3='libmp3lame'; flac='flac' }
foreach ($ext in $encoders.Keys) {
    & $FFmpeg -nostdin -loglevel error -f lavfi -i 'sine=frequency=440:sample_rate=44100:duration=6' -ac 2 -c:a $encoders[$ext] -metadata title=Sample -metadata artist=Test "$diag\样本 测试.$ext"
    if ($LASTEXITCODE) { throw "Failed to generate $ext" }
}
$n = (Resolve-Path "$PSScriptRoot\..\CloudLitePlayer\Native").Path
$code=@'
using System;
using System.Runtime.InteropServices;
public static class UltraDecoderCheck {
[DllImport("BASSBASE")] public static extern bool BASS_Init(int d, uint f, uint flags,IntPtr w, IntPtr c);
[DllImport("BASSBASE",CharSet=CharSet.Unicode,ExactSpelling=true)] public static extern int BASS_PluginLoad(string path,uint flags);
[DllImport("BASSBASE",CharSet=CharSet.Unicode,ExactSpelling=true)] public static extern int BASS_StreamCreateFile(bool mem,string path,long pos,long len,uint flags);
[DllImport("BASSBASE")] public static extern long BASS_ChannelGetLength(int h,int mode);
[DllImport("BASSBASE")] public static extern double BASS_ChannelBytes2Seconds(int h,long pos);
[DllImport("BASSBASE")] public static extern int BASS_ChannelGetData(int h,byte[] buf,int len);
[DllImport("BASSBASE")] public static extern bool BASS_ChannelSetPosition(int h,long pos,int mode);
[DllImport("BASSBASE")] public static extern bool BASS_StreamFree(int h);
[DllImport("BASSBASE")] public static extern int BASS_ErrorGetCode();
[DllImport("BASSBASE")] public static extern bool BASS_Free();
public static void Run(string[] files) {
    if (!BASS_Init(0,44100,0,IntPtr.Zero,IntPtr.Zero)) throw new Exception("Cannot initialize no-output device");
    try {
        foreach (string plugin in new[]{"bassopus","bassflac"})
            if (BASS_PluginLoad(@"ROOT\"+plugin+".dll",0x80000000)==0) throw new Exception(plugin);
        for (int pass=0;pass<2;pass++)
        foreach (string f in files) {
            int h=BASS_StreamCreateFile(false,f,0,0,0x80220000);
            if(h==0) throw new Exception(f+" open failed: "+BASS_ErrorGetCode());
            try {
                long n=BASS_ChannelGetLength(h,0);
                double seconds=BASS_ChannelBytes2Seconds(h,n);
                byte[] b=new byte[2048];
                if (Math.Abs(seconds-6)>0.4 || BASS_ChannelGetData(h,b,2048)!=2048 ||
                    !BASS_ChannelSetPosition(h,n/2,0) || BASS_ChannelGetData(h,b,2048)!=2048)
                    throw new Exception(f+" failed decode/seek");
                Console.WriteLine("PASS decode/seek pass "+(pass+1)+" "+System.IO.Path.GetExtension(f)+" "+seconds+"s");
            } finally { BASS_StreamFree(h); }
        }
    } finally { BASS_Free(); }
}}
'@
Add-Type -TypeDefinition ($code.Replace('"BASSBASE"','@"'+$n+'\bass.dll"').Replace('ROOT',$n))
[UltraDecoderCheck]::Run([string[]](Get-ChildItem -LiteralPath $diag -File).FullName)
if ($exportFixtures) { Write-Output "Fixtures for PURETUNE_FIXTURES = $diag" }
}
