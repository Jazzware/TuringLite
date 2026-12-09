using System.Text;
using HidSharp;
using HidSharp.Reports;

namespace TuringLite;

public enum BatteryKind { Unknown, Mouse, Keyboard, Headset, Other }

/// <summary>Una lectura de batería. Percent es null si el dispositivo está conectado pero apagado o fuera de alcance.</summary>
public sealed record BatteryInfo(string Id, string Name, BatteryKind Kind, int? Percent, bool Charging, string Source);

/// <summary>
/// Baterías de periféricos inalámbricos, leídas directamente por USB HID (sin G HUB ni administrador):
/// - Logitech LIGHTSPEED/Unifying/Bolt y dispositivos directos: protocolo HID++ 2.0
///   (características 0x1004 Unified Battery, 0x1000 Battery Status y 0x1001 Battery Voltage).
/// - ASTRO A50 Gen 5 (base 046D:0B1C): protocolo propio de la base, documentado por HeadsetControl
///   (https://github.com/Sapd/HeadsetControl, GPL-3.0).
/// Solo se envían peticiones de lectura.
/// </summary>
public static class BatteryReader
{
    const int Logitech = 0x046D;

    public static List<BatteryInfo> ReadAll(Action<string>? log = null)
    {
        var result = new List<BatteryInfo>();
        foreach (var read in new Func<Action<string>?, IEnumerable<BatteryInfo>>[] { Hidpp.Read, AstroA50.Read })
        {
            try { result.AddRange(read(log)); }
            catch (Exception ex) { log?.Invoke("Error: " + ex.Message); }
        }
        // El mismo dispositivo puede verse dos veces (p. ej. un ratón cargando por cable y también en su receptor):
        // se queda la lectura con batería y, si la hay, la que dice que está cargando.
        return result.GroupBy(b => b.Id)
            .Select(g => g.OrderByDescending(b => b.Percent != null).ThenByDescending(b => b.Charging).First())
            .ToList();
    }

    /// <summary>Colecciones HID de un VID/PID con una página de uso concreta (cada colección es una ruta distinta en Windows).</summary>
    internal static IEnumerable<HidDevice> Collections(int vid, int? pid, uint usagePage, uint? usage = null)
    {
        foreach (var d in DeviceList.Local.GetHidDevices(vid))
        {
            if (pid != null && d.ProductID != pid) continue;
            uint[] usages;
            try
            {
                usages = d.GetReportDescriptor().DeviceItems.SelectMany(i => i.Usages.GetAllValues()).ToArray();
            }
            catch (Exception) { continue; }
            if (usages.Any(u => u >> 16 == usagePage && (usage == null || (u & 0xFFFF) == usage))) yield return d;
        }
    }

    internal static string Hex(byte[] b, int n) => string.Join(" ", b.Take(n).Select(x => x.ToString("X2")));
}

/// <summary>Dispositivos que muestra un componente de baterías según su configuración.</summary>
public static class BatteryFilter
{
    public static List<BatteryInfo> Apply(IReadOnlyList<BatteryInfo> all, WidgetConfig c) =>
        all.Where(b => (c.Devices.Count == 0 || c.Devices.Contains(b.Id)) && !(c.HideOffline && b.Percent == null)).ToList();
}

/// <summary>
/// Últimas lecturas de batería, compartidas por todos los componentes. Lee en segundo plano cada minuto,
/// y solo desde que algún componente lo pide: sin componente de baterías no se habla con los dispositivos.
/// </summary>
public static class BatteryCache
{
    static readonly TimeSpan Every = TimeSpan.FromSeconds(60);
    static readonly object Gate = new();
    static System.Threading.Timer? _timer;
    static int _busy;
    static IReadOnlyList<BatteryInfo> _latest = Array.Empty<BatteryInfo>();

    /// <summary>Lecturas más recientes (vacío hasta que termina la primera lectura).</summary>
    public static IReadOnlyList<BatteryInfo> Latest { get { Start(); return _latest; } }

    /// <summary>Ya se completó al menos una lectura.</summary>
    public static bool Ready { get; private set; }

    static void Start()
    {
        if (_timer != null) return;
        lock (Gate) _timer ??= new System.Threading.Timer(_ => Poll(), null, TimeSpan.Zero, Every);
    }

    /// <summary>
    /// Un fallo puntual (otra app usando el dispositivo) no borra el último valor, pero solo durante una lectura:
    /// un dispositivo apagado pasa a "--" en la siguiente (uno o dos minutos como mucho).
    /// </summary>
    static readonly TimeSpan KeepLast = TimeSpan.FromSeconds(70);
    static readonly Dictionary<string, (BatteryInfo Info, DateTime At)> Seen = new();

    static void Poll()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return; // la anterior aún no terminó
        try
        {
            var now = DateTime.UtcNow;
            var fresh = BatteryReader.ReadAll();
            var result = new List<BatteryInfo>();
            foreach (var b in fresh)
            {
                if (b.Percent != null) { Seen[b.Id] = (b, now); result.Add(b); }
                else if (Seen.TryGetValue(b.Id, out var last) && now - last.At < KeepLast) result.Add(last.Info);
                else result.Add(b);
            }
            // Un dispositivo que no apareció en esta lectura pero sí hace poco se mantiene con su último valor.
            foreach (var (id, last) in Seen)
                if (result.All(r => r.Id != id) && now - last.At < KeepLast) result.Add(last.Info);
            _latest = result;
            Ready = true;
        }
        catch (Exception) { /* conserva la última lectura */ }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }
}

/// <summary>HID++ 2.0 de Logitech sobre la colección de informes largos (ID 0x11, 20 bytes; página 0xFF00, uso 0x0002).</summary>
static class Hidpp
{
    const byte LongReport = 0x11;
    const byte SoftwareId = 0x0B;           // identifica nuestras peticiones; G HUB usa otros
    // Un ratón LIGHTSPEED en reposo tarda ~800 ms en contestar (medido con un PRO X2 SUPERSTRIKE).
    const int ReplyTimeoutMs = 1500;
    const int PingTimeoutMs = 1500;

    /// <summary>Dispositivo emparejado en un receptor, según sus registros (existe aunque esté apagado).</summary>
    sealed record Paired(byte Index, string Serial, string Name, BatteryKind Kind);

    public static IEnumerable<BatteryInfo> Read(Action<string>? log)
    {
        var list = new List<BatteryInfo>();
        // Cada receptor o dispositivo expone dos colecciones HID++: informes cortos (uso 1) y largos (uso 2).
        // Se agrupan por su instancia USB para no confundir dos receptores del mismo modelo.
        var shorts = BatteryReader.Collections(0x046D, null, 0xFF00, 0x0001).ToList();
        foreach (var dev in BatteryReader.Collections(0x046D, null, 0xFF00, 0x0002))
        {
            if (!dev.TryOpen(out HidStream stream)) { log?.Invoke($"HID++ {dev.ProductID:X4}: no se pudo abrir"); continue; }
            using (stream)
            {
                stream.ReadTimeout = ReplyTimeoutMs;
                stream.WriteTimeout = ReplyTimeoutMs;
                int outLen = dev.GetMaxOutputReportLength();
                string key = InstanceKey(dev.DevicePath);
                log?.Invoke($"HID++ {dev.ProductID:X4} [{key}]: abierto");

                var shortDev = shorts.FirstOrDefault(d => d.ProductID == dev.ProductID && InstanceKey(d.DevicePath) == key);
                var paired = shortDev != null ? PairedDevices(shortDev, stream, log) : new List<Paired>();
                if (paired.Count > 0)
                {
                    // Receptor: un elemento por dispositivo emparejado, encendido o no.
                    foreach (var p in paired)
                        list.Add(ReadDevice(stream, outLen, p.Index, $"logi:{p.Serial}", p.Name, p.Kind, log)
                                 ?? new BatteryInfo($"logi:{p.Serial}", p.Name, p.Kind, null, false, "HID++"));
                }
                else if (Request(stream, outLen, 0xFF, 0x00, 1, log, PingTimeoutMs, 0, 0, 0x5A) != null)
                {
                    // Dispositivo directo (con cable, cargando, o con su propio dongle): contesta en 0xFF, y a veces
                    // en cualquier índice, así que no se prueban más. Se identifica por su número de serie, el mismo
                    // que da su receptor, para que cuente como un solo dispositivo.
                    string id = UnitId(stream, outLen, 0xFF, key, log) is { } unit ? $"logi:{unit}" : $"logi:{dev.ProductID:X4}:{key}";
                    if (ReadDevice(stream, outLen, 0xFF, id, null, BatteryKind.Unknown, log) is { } info) list.Add(info);
                }
                else
                {
                    // Receptor sin registro de emparejamiento: se prueban los índices de sus dispositivos.
                    foreach (byte index in new byte[] { 1, 2, 3, 4, 5, 6 })
                    {
                        string baseId = $"logi:{dev.ProductID:X4}:{key}:{index:X2}";
                        string id = UnitId(stream, outLen, index, baseId, log) is { } unit ? $"logi:{unit}" : baseId;
                        if (ReadDevice(stream, outLen, index, id, null, BatteryKind.Unknown, log) is { } info) list.Add(info);
                    }
                }
            }
        }
        return list;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Units = new();

    /// <summary>Número de serie (unit ID) con la característica 0x0003 Device Information. Se guarda por ruta.</summary>
    static string? UnitId(HidStream s, int outLen, byte index, string cacheKey, Action<string>? log)
    {
        if (Units.TryGetValue(cacheKey, out var known)) return known;
        if (Feature(s, outLen, index, 0x0003, log) is not byte f || f == 0) return null;
        if (Request(s, outLen, index, f, 0, log) is not { } info) return null;
        var unit = $"{info[1]:X2}{info[2]:X2}{info[3]:X2}{info[4]:X2}";
        if (unit == "00000000") return null;
        Units[cacheKey] = unit;
        return unit;
    }

    /// <summary>Parte de la ruta del dispositivo que comparten las colecciones de un mismo receptor.</summary>
    static string InstanceKey(string path)
    {
        var m = System.Text.RegularExpressions.Regex.Match(path.ToLowerInvariant(), @"#([0-9a-f]+&[0-9a-f]+)&");
        return m.Success ? m.Groups[1].Value : path;
    }

    /// <summary>
    /// Registro 0x2B5 del receptor (HID++ 1.0): emparejamiento (0x20+n), número de serie (0x30+n) y nombre (0x40+n).
    /// La petición va por la colección corta y la respuesta llega por la larga.
    /// </summary>
    static List<Paired> PairedDevices(HidDevice shortDev, HidStream longStream, Action<string>? log)
    {
        var list = new List<Paired>();
        if (!shortDev.TryOpen(out HidStream s)) return list;
        using (s)
        {
            int outLen = shortDev.GetMaxOutputReportLength();
            for (byte n = 1; n <= 6; n++)
            {
                if (ReadRegister(s, outLen, longStream, (byte)(0x20 + n - 1)) is not { } pair) continue;
                var ext = ReadRegister(s, outLen, longStream, (byte)(0x30 + n - 1));
                var nameReg = ReadRegister(s, outLen, longStream, (byte)(0x40 + n - 1));
                string serial = ext != null ? $"{ext[1]:X2}{ext[2]:X2}{ext[3]:X2}{ext[4]:X2}" : $"{shortDev.ProductID:X4}-{n}";
                string name = "Logitech";
                if (nameReg != null)
                {
                    int len = Math.Min(nameReg[1], nameReg.Length - 2);
                    name = Encoding.ASCII.GetString(nameReg, 2, Math.Max(0, len)).Trim();
                }
                var kind = (pair[7] & 0x0F) switch
                {
                    1 => BatteryKind.Keyboard,
                    2 or 8 or 9 => BatteryKind.Mouse,
                    0x0A => BatteryKind.Headset,
                    _ => BatteryKind.Other,
                };
                log?.Invoke($"  emparejado {n}: {name} ({kind}) serie {serial}");
                list.Add(new Paired(n, serial, name, kind));
            }
        }
        return list;
    }

    /// <summary>Lee un registro largo del receptor (0x83, registro 0xB5). Devuelve los 16 bytes desde el parámetro.</summary>
    static byte[]? ReadRegister(HidStream shortStream, int outLen, HidStream longStream, byte param)
    {
        var req = new byte[Math.Max(outLen, 7)];
        req[0] = 0x10; req[1] = 0xFF; req[2] = 0x83; req[3] = 0xB5; req[4] = param;
        try { shortStream.Write(req, 0, outLen); }
        catch (Exception) { return null; }
        var reply = new byte[64];
        var deadline = DateTime.UtcNow.AddMilliseconds(400);
        while (DateTime.UtcNow < deadline)
        {
            int n;
            longStream.ReadTimeout = Math.Max(1, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
            try { n = longStream.Read(reply, 0, reply.Length); }
            catch (TimeoutException) { return null; }
            catch (IOException) { return null; }
            if (n >= 20 && reply[1] == 0xFF && reply[2] == 0x83 && reply[3] == 0xB5 && reply[4] == param)
            {
                var data = new byte[16];
                Array.Copy(reply, 4, data, 0, 16);
                return data;
            }
        }
        return null;
    }

    /// <summary>Lo que no cambia de un dispositivo: nombre, tipo y dónde se lee su batería.</summary>
    sealed record Known(string Name, BatteryKind Kind, byte FeatureIndex, ushort Feature);

    /// <summary>Datos fijos por dispositivo: tras la primera lectura, cada actualización es una sola petición.</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Known> Cache = new();

    static BatteryInfo? ReadDevice(HidStream s, int outLen, byte index, string id, string? knownName, BatteryKind knownKind, Action<string>? log)
    {
        if (Cache.TryGetValue(id, out var known))
        {
            // Un reintento: si tampoco contesta, está apagado o fuera de alcance.
            if ((ReadLevel(s, outLen, index, known.FeatureIndex, known.Feature, log)
                 ?? ReadLevel(s, outLen, index, known.FeatureIndex, known.Feature, log)) is { } level)
                return new BatteryInfo(id, known.Name, known.Kind, level.Percent, level.Charging, "HID++");
            Cache.TryRemove(id, out _); // no contestó: la próxima vez se vuelve a identificar desde cero
            return null;
        }

        // Ping (raíz, función 1): solo los dispositivos HID++ 2.0 encendidos responden con la versión.
        var ping = Request(s, outLen, index, 0x00, 1, log, PingTimeoutMs, 0, 0, 0x5A);
        if (ping == null) return null;
        string name = Name(s, outLen, index, log) ?? knownName ?? $"Logitech #{index}";
        var kind = Kind(s, outLen, index, log);
        if (kind is BatteryKind.Unknown or BatteryKind.Other && knownKind != BatteryKind.Unknown) kind = knownKind;

        foreach (ushort feature in new ushort[] { 0x1004, 0x1000, 0x1001 })
        {
            if (Feature(s, outLen, index, feature, log) is not byte f || f == 0) continue;
            if (ReadLevel(s, outLen, index, f, feature, log) is not { } level) continue;
            Cache[id] = new Known(name, kind, f, feature);
            log?.Invoke($"  índice {index:X2}: {name} ({kind}) → {level.Percent} %{(level.Charging ? " cargando" : "")} (0x{feature:X4})");
            return new BatteryInfo(id, name, kind, level.Percent, level.Charging, "HID++");
        }
        log?.Invoke($"  índice {index:X2}: {name} ({kind}) sin característica de batería");
        return new BatteryInfo(id, name, kind, null, false, "HID++");
    }

    /// <summary>Nivel con la característica de batería que tenga el dispositivo.</summary>
    static (int Percent, bool Charging)? ReadLevel(HidStream s, int outLen, byte index, byte f, ushort feature, Action<string>? log)
    {
        switch (feature)
        {
            case 0x1004 when Request(s, outLen, index, f, 1, log) is { } u:
                return (u[0], u[2] is 1 or 2 or 3);
            case 0x1000 when Request(s, outLen, index, f, 0, log) is { } b:
                return (b[0], b[2] is 1 or 2 or 3);
            case 0x1001 when Request(s, outLen, index, f, 0, log) is { } v:
                return (FromMillivolts((v[0] << 8) | v[1]), (v[2] & 0x80) != 0);
            default:
                return null;
        }
    }

    /// <summary>Índice de una característica (raíz, función 0). 0 = no la tiene.</summary>
    static byte? Feature(HidStream s, int outLen, byte index, ushort feature, Action<string>? log) =>
        Request(s, outLen, index, 0x00, 0, log, (byte)(feature >> 8), (byte)feature) is { } r ? r[0] : null;

    static string? Name(HidStream s, int outLen, byte index, Action<string>? log)
    {
        if (Feature(s, outLen, index, 0x0005, log) is not byte f || f == 0) return null;
        if (Request(s, outLen, index, f, 0, log) is not { } count) return null;
        var sb = new StringBuilder();
        while (sb.Length < count[0])
        {
            if (Request(s, outLen, index, f, 1, log, (byte)sb.Length) is not { } part) break;
            int before = sb.Length;
            foreach (var c in part) { if (c == 0 || sb.Length >= count[0]) break; sb.Append((char)c); }
            if (sb.Length == before) break;
        }
        return sb.Length > 0 ? sb.ToString().Trim() : null;
    }

    static BatteryKind Kind(HidStream s, int outLen, byte index, Action<string>? log)
    {
        if (Feature(s, outLen, index, 0x0005, log) is not byte f || f == 0) return BatteryKind.Unknown;
        if (Request(s, outLen, index, f, 2, log) is not { } t) return BatteryKind.Unknown;
        return t[0] switch
        {
            0 or 2 => BatteryKind.Keyboard,
            3 or 4 or 5 => BatteryKind.Mouse,
            8 => BatteryKind.Headset,
            _ => BatteryKind.Other,
        };
    }

    /// <summary>Envía una petición HID++ 2.0 y devuelve los 16 bytes de parámetros de la respuesta, o null.</summary>
    static byte[]? Request(HidStream s, int outLen, byte index, byte feature, byte function, Action<string>? log, params byte[] args) =>
        Request(s, outLen, index, feature, function, log, ReplyTimeoutMs, args);

    static byte[]? Request(HidStream s, int outLen, byte index, byte feature, byte function, Action<string>? log, int timeoutMs, params byte[] args)
    {
        var buf = new byte[Math.Max(outLen, 20)];
        buf[0] = LongReport;
        buf[1] = index;
        buf[2] = feature;
        buf[3] = (byte)((function << 4) | SoftwareId);
        Array.Copy(args, 0, buf, 4, Math.Min(args.Length, 16));
        try { s.Write(buf, 0, outLen); }
        catch (Exception) { return null; }

        var reply = new byte[64];
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            int n;
            s.ReadTimeout = Math.Max(1, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
            try { n = s.Read(reply, 0, reply.Length); }
            catch (TimeoutException) { return null; }
            catch (IOException) { return null; }
            if (n < 7 || reply[1] != index) continue;
            // Error HID++ 2.0 (0xFF) o HID++ 1.0 (0x8F): el dispositivo no está o no entiende la petición.
            if ((reply[2] == 0xFF || reply[2] == 0x8F) && reply[3] == feature) return null;
            if (reply[0] != LongReport || reply[2] != feature || reply[3] != buf[3]) continue; // notificación u otra app
            var p = new byte[16];
            Array.Copy(reply, 4, p, 0, Math.Min(16, n - 4));
            return p;
        }
        return null;
    }

    /// <summary>Curva de descarga típica de una celda Li-ion (mV → %), la misma aproximación que usan Solaar y otros.</summary>
    static readonly (int mV, int Pct)[] Curve =
    {
        (4186, 100), (4067, 90), (3989, 80), (3922, 70), (3859, 60), (3811, 50),
        (3778, 40), (3751, 30), (3717, 20), (3671, 10), (3646, 5), (3579, 2), (3500, 0),
    };

    static int FromMillivolts(int mv)
    {
        if (mv >= Curve[0].mV) return 100;
        for (int i = 1; i < Curve.Length; i++)
        {
            var (hiV, hiP) = Curve[i - 1];
            var (loV, loP) = Curve[i];
            if (mv >= loV) return loP + (hiP - loP) * (mv - loV) / (hiV - loV);
        }
        return 0;
    }
}

/// <summary>
/// ASTRO A50 Gen 5: base USB 046D:0B1C, interfaz HID de fabricante (página 0xFF32). Tramas de 64 bytes con ID 0x02.
/// Petición de batería: 02 0C 03 00 06 0C. Respuesta: 02 0C 06 00 06 xx [nivel bruto] [nivel %] [en base/cargando].
/// El porcentaje que muestra G HUB es el byte 7 (comprobado: 3A 3C → G HUB 60 %); el byte 6 va unos puntos por debajo.
/// Protocolo según HeadsetControl (lib/devices/logitech_astro_a50.hpp, GPL-3.0).
/// </summary>
static class AstroA50
{
    const int Pid = 0x0B1C;

    public static IEnumerable<BatteryInfo> Read(Action<string>? log)
    {
        var list = new List<BatteryInfo>();
        foreach (var dev in BatteryReader.Collections(0x046D, Pid, 0xFF32))
        {
            if (!dev.TryOpen(out HidStream s)) { log?.Invoke("ASTRO A50: no se pudo abrir la base"); continue; }
            using (s)
            {
                s.ReadTimeout = 800;
                s.WriteTimeout = 800;
                int outLen = dev.GetMaxOutputReportLength();
                var req = new byte[outLen];
                new byte[] { 0x02, 0x0C, 0x03, 0x00, 0x06, 0x0C }.CopyTo(req, 0);
                log?.Invoke($"ASTRO A50: abierta (informe de salida {outLen} bytes)");
                try { s.Write(req, 0, outLen); }
                catch (Exception ex) { log?.Invoke("ASTRO A50: fallo al escribir: " + ex.Message); continue; }

                var reply = new byte[Math.Max(dev.GetMaxInputReportLength(), 64)];
                var deadline = DateTime.UtcNow.AddMilliseconds(1500);
                int? percent = null;
                bool docked = false;
                while (DateTime.UtcNow < deadline)
                {
                    int n;
                    try { n = s.Read(reply, 0, reply.Length); }
                    catch (TimeoutException) { break; }
                    catch (IOException) { break; }
                    log?.Invoke("  recibido: " + BatteryReader.Hex(reply, Math.Min(n, 12)));
                    if (n >= 9 && reply[0] == 0x02 && reply[4] == 0x06)
                    {
                        percent = reply[7] <= 100 ? reply[7] : reply[6] <= 100 ? reply[6] : null;
                        docked = reply[8] == 1;
                        break;
                    }
                }
                list.Add(new BatteryInfo("astro:0B1C", "ASTRO A50", BatteryKind.Headset, percent, docked, "ASTRO"));
            }
        }
        return list;
    }
}
