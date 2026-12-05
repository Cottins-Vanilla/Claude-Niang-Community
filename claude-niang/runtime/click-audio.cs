// Click sounds for the widget: two waveOut outputs (press, release), each on its own
// worker thread. PlaySound has a single output, and stopping a playing sound there
// blocked for 0.1-0.6 s on some drivers, so a quick click lost its press sound.
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
// One pre-scaled 16-bit PCM click sound.
public sealed class ClaudeClickClip {
 public readonly byte[] Data; public readonly int Rate; public readonly int Channels;
 public ClaudeClickClip(byte[] data,int rate,int channels){
  if(data==null||data.Length<2)throw new ArgumentException("data");
  if(channels<1||channels>2||rate<8000||rate>192000)throw new ArgumentException("format");
  Data=data;Rate=rate;Channels=channels;
 }
 public static ClaudeClickClip Scale(byte[] source,int offset,int length,int rate,int channels,double volume){
  var output=new byte[length];
  for(int i=0;i+1<length;i+=2){
   int value=(short)(source[offset+i]|(source[offset+i+1]<<8));
   int scaled=(int)Math.Round(value*volume,MidpointRounding.AwayFromZero);
   short sample=(short)Math.Max(-32768,Math.Min(32767,scaled));
   output[i]=(byte)(sample&255);output[i+1]=(byte)((sample>>8)&255);
  }
  return new ClaudeClickClip(output,rate,channels);
 }
}
// One waveOut output with its own worker thread. Press and release each get one,
// so starting one sound never has to stop (and wait for) the other.
public sealed class ClaudeClickVoice : IDisposable {
 [StructLayout(LayoutKind.Sequential)] private struct WaveFormat { public ushort Tag, Channels; public uint Rate, BytesPerSecond; public ushort Align, Bits, Extra; }
 [StructLayout(LayoutKind.Sequential)] private struct WaveHeader { public IntPtr Data; public uint Length, Recorded; public IntPtr User; public uint Flags, Loops; public IntPtr Next, Reserved; }
 [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr handle, IntPtr device, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
 [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, int size);
 [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, int size);
 [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr handle, IntPtr header, int size);
 [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr handle);
 [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr handle);
 private sealed class Command { public ClaudeClickClip Clip; public long Number; public bool Warm; }
 private static readonly int HeaderSize = Marshal.SizeOf(typeof(WaveHeader));
 // One pending command: a slow driver must not pile up stale clicks of this voice.
 private readonly BlockingCollection<Command> queue = new BlockingCollection<Command>(1);
 private readonly Thread worker;
 private readonly int idleMilliseconds;
 private IntPtr device = IntPtr.Zero, header = IntPtr.Zero, buffer = IntPtr.Zero;
 private int bufferSize, openRate, openChannels;
 private bool prepared, closed;
 private long requested, started;
 private long startedAt;
 private volatile string error;
 private double lastCallMs;
 public string Error { get { return error; } }
 public double LastCallMilliseconds { get { return Interlocked.CompareExchange(ref lastCallMs, 0, 0); } }
 public bool IsOpen { get { return device != IntPtr.Zero; } }
 // Seconds since the newest requested sound really started; -1 while it is still waiting for the driver.
 public double Elapsed {
  get {
   if (Interlocked.Read(ref started) < Interlocked.Read(ref requested)) return -1;
   long at = Interlocked.Read(ref startedAt);
   if (at == 0) return double.MaxValue;
   return (double)(Stopwatch.GetTimestamp() - at) / Stopwatch.Frequency;
  }
 }
 public ClaudeClickVoice(string name, int idleMilliseconds) {
  this.idleMilliseconds = idleMilliseconds;
  header = Marshal.AllocHGlobal(HeaderSize);
  worker = new Thread(Loop); worker.IsBackground = true; worker.Name = name; worker.Start();
 }
 public void Play(ClaudeClickClip clip) { Enqueue(clip); }
 public void Stop() { Enqueue(null); }
 // Opens the output ahead of a click (opening takes ~0.1 s); never replaces a waiting sound.
 public void Warm(ClaudeClickClip clip) {
  if (clip == null) return;
  lock (queue) {
   if (closed || device != IntPtr.Zero || queue.Count > 0) return;
   queue.TryAdd(new Command { Clip = clip, Number = Interlocked.Read(ref requested), Warm = true });
  }
 }
 private void Enqueue(ClaudeClickClip clip) {
  lock (queue) {
   if (closed) return;
   var command = new Command { Clip = clip, Number = Interlocked.Increment(ref requested) };
   if (!queue.TryAdd(command)) { Command stale; queue.TryTake(out stale); queue.TryAdd(command); }
  }
 }
 private void Loop() {
  try {
   while (true) {
    Command command;
    bool got;
    try { got = queue.TryTake(out command, device == IntPtr.Zero ? Timeout.Infinite : idleMilliseconds); }
    catch (InvalidOperationException) { break; }
    if (!got) { if (queue.IsCompleted) break; if (!Playing()) Close(); continue; }
    if (queue.IsAddingCompleted) break;
    if (command.Warm) { try { Open(command.Clip); } catch (Exception ex) { error = ex.Message; } continue; }
    var clock = Stopwatch.StartNew();
    Run(command.Clip);
    Interlocked.Exchange(ref lastCallMs, clock.Elapsed.TotalMilliseconds);
    if (command.Clip != null) Interlocked.Exchange(ref startedAt, Stopwatch.GetTimestamp());
    Interlocked.Exchange(ref started, command.Number);
   }
  } finally {
   Close();
   lock (queue) { closed = true; queue.Dispose(); }
   if (buffer != IntPtr.Zero) { Marshal.FreeHGlobal(buffer); buffer = IntPtr.Zero; }
   if (header != IntPtr.Zero) { Marshal.FreeHGlobal(header); header = IntPtr.Zero; }
  }
 }
 private bool Playing() {
  if (!prepared) return false;
  var h = (WaveHeader)Marshal.PtrToStructure(header, typeof(WaveHeader));
  return (h.Flags & 1) == 0; // WHDR_DONE
 }
 private void Check(int result, string what) { if (result != 0) throw new InvalidOperationException(what + " failed (" + result + ")"); }
 private void Release() {
  if (device == IntPtr.Zero) return;
  waveOutReset(device);
  if (prepared) { waveOutUnprepareHeader(device, header, HeaderSize); prepared = false; }
 }
 private void Close() {
  if (device == IntPtr.Zero) return;
  try { Release(); } finally { waveOutClose(device); device = IntPtr.Zero; }
 }
 private void Open(ClaudeClickClip clip) {
  if (device != IntPtr.Zero && openRate == clip.Rate && openChannels == clip.Channels) return;
  Close();
  var format = new WaveFormat { Tag = 1, Channels = (ushort)clip.Channels, Rate = (uint)clip.Rate, Bits = 16 };
  format.Align = (ushort)(clip.Channels * 2); format.BytesPerSecond = (uint)(clip.Rate * format.Align);
  IntPtr handle;
  Check(waveOutOpen(out handle, new IntPtr(-1), ref format, IntPtr.Zero, IntPtr.Zero, 0), "waveOutOpen");
  device = handle; openRate = clip.Rate; openChannels = clip.Channels;
 }
 private void Run(ClaudeClickClip clip) {
  for (int attempt = 0; attempt < 2; attempt++) {
   try {
    if (clip == null) { Release(); error = null; return; }
    Open(clip);
    Release();
    if (bufferSize < clip.Data.Length) {
     if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
     buffer = Marshal.AllocHGlobal(clip.Data.Length); bufferSize = clip.Data.Length;
    }
    Marshal.Copy(clip.Data, 0, buffer, clip.Data.Length);
    Marshal.StructureToPtr(new WaveHeader { Data = buffer, Length = (uint)clip.Data.Length }, header, false);
    Check(waveOutPrepareHeader(device, header, HeaderSize), "waveOutPrepareHeader"); prepared = true;
    Check(waveOutWrite(device, header, HeaderSize), "waveOutWrite");
    error = null; return;
   } catch (Exception ex) {
    // A removed or changed output device: reopen once on the current default device.
    error = ex.Message;
    try { Close(); } catch { device = IntPtr.Zero; prepared = false; }
   }
  }
 }
 public void Dispose() { lock (queue) { if (!closed) { closed = true; queue.CompleteAdding(); } } }
 public void Wait(int milliseconds) { worker.Join(milliseconds); }
}
// The widget's two click voices.
public sealed class ClaudeClickPlayer : IDisposable {
 public readonly ClaudeClickVoice Press, Release;
 public ClaudeClickPlayer() : this(30000) {}
 public ClaudeClickPlayer(int idleMilliseconds) {
  Press = new ClaudeClickVoice("claude-click-press", idleMilliseconds);
  Release = new ClaudeClickVoice("claude-click-release", idleMilliseconds);
 }
 public string Error { get { return Press.Error ?? Release.Error; } }
 public void Stop() { Press.Stop(); Release.Stop(); }
 public void Warm(ClaudeClickClip press, ClaudeClickClip release) { Press.Warm(press); Release.Warm(release); }
 public void Dispose() { Press.Dispose(); Release.Dispose(); }
 public void Wait(int milliseconds) { Press.Wait(milliseconds); Release.Wait(milliseconds); }
}
