# LAN Direct File Transfer

A lightweight Windows desktop app that transfers files directly between two laptops joined by an
Ethernet (LAN) cable — **no internet, Wi-Fi, cloud, shared folders, SMB, or manual network setup.**
Plug in the cable, open the app on both machines, and they find each other automatically.

Built per the project PRD (v1.0).

---

## Tech stack

| Part | Choice |
|------|--------|
| Runtime | .NET 8 (LTS) |
| Language | C# 12 |
| UI | WPF + MVVM (`CommunityToolkit.Mvvm`) |
| Discovery | UDP broadcast — port **50505** |
| Handshake + transfer | TCP — port **50506** |
| Adapter detection | `System.Net.NetworkInformation` (+ `NetworkChange` events) |
| Integrity | `System.Security.Cryptography` SHA-256 (streamed, no extra read pass) |
| Packaging | self-contained single-file `.exe` (win-x64) |

The only third-party package is `CommunityToolkit.Mvvm`; everything else is the .NET base library.

## Architecture (the five PRD layers)

```
src/LanDrop/
├─ Protocol/         wire format
│  ├─ AppProtocol.cs      shared constants (ports, app id, buffer sizes)
│  ├─ ControlMessage.cs   JSON control messages + file metadata
│  └─ MessageChannel.cs   length-prefixed framing  [4-byte length][UTF-8 JSON]
├─ Services/
│  ├─ EthernetMonitor.cs  Layer 1 — wired-link detection (read-only)
│  ├─ DiscoveryService.cs Layer 2 — UDP broadcast discovery + self-filtering
│  ├─ TransferServer.cs   Layers 3+4 (receive) — handshake + checksum-verified receive
│  └─ TransferClient.cs   Layers 3+4 (send)    — handshake + streamed send
├─ Models/           PeerInfo, TransferItem, enums
├─ ViewModels/       MainViewModel — wires services to the dashboard
├─ Ui/               value converters (sizes, speeds, ETA, colours)
├─ MainWindow.xaml   Layer 5 — dashboard + drag-and-drop surface
└─ App.xaml.cs       guaranteed cleanup on exit / crash
```

**Wire protocol**

- *Discovery (UDP 50505):* each instance broadcasts a `DiscoveryRequest` every 2 s on every Ethernet
  subnet's broadcast address; peers reply with `DiscoveryResponse`. A random per-run `instanceId`
  lets an instance ignore its own packets.
- *Handshake + transfer (TCP 50506):* `Hello → HelloOk` verifies the peer runs this app (Layer 3).
  For a transfer: `TransferRequest → Accept/Reject`, then per file
  `FileBegin → <raw bytes> → FileEnd{sha256} → FileAck`, then `Done`. The receiver hashes bytes as
  they arrive and compares against the trailing hash before promoting the file from its `.lan-part`
  temp name to its final name.

---

## Build & run (developer machine)

> `dotnet` lives at `C:\Program Files\dotnet`. If it isn't on your PATH, prepend it first:
> `$env:PATH = "C:\Program Files\dotnet;$env:PATH"`

```powershell
# restore + run from source
dotnet run --project "src\LanDrop\LanDrop.csproj"
```

## Publish the portable .exe (for the two laptops)

```powershell
dotnet publish "src\LanDrop\LanDrop.csproj" -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
  -o publish
```

Result: **`publish\LanDrop.exe`** (~68 MB). Copy this single file to each laptop — it needs no
.NET install and no setup.

---

## How to use

1. Connect the two laptops with an Ethernet cable (a modern PC negotiates auto-MDIX, so a straight
   cable is fine). Wait a few seconds for both to self-assign `169.254.x.x` link-local addresses.
2. Run `LanDrop.exe` on **both** laptops.
3. Each shows **Ethernet: Connected → Peer: Found → Ready: Yes**, plus the other device's name/IP.
4. On the sending laptop, **drag files onto the window** (or click **Select Files…**).
5. The receiving laptop gets an **Accept / Reject** prompt; on accept, files stream into its receive
   folder with live progress, speed and ETA.

Default receive folder: `…\Downloads\LAN Direct File Transfer` (changeable via **Receive Folder…**).

### Windows Firewall (one-time)

The first run may show a **Windows Defender Firewall** prompt asking to allow `LanDrop` on the
network — click **Allow** (tick *Private* networks; for a direct cable the link is often *Public*,
so allow that too). The app **never adds firewall rules itself** (per the non-invasive requirement);
it relies on this standard one-time OS prompt. If *Peer: Waiting* never becomes *Found*, an
over-strict firewall blocking inbound UDP/TCP on the link is the usual cause.

---

## PRD coverage (v1)

| Req | Status |
|-----|--------|
| FR-01 Ethernet detection | ✅ live, read-only |
| FR-02 Peer discovery (UDP) | ✅ |
| FR-03 Handshake verification (TCP) | ✅ `Hello/HelloOk` |
| FR-04 Device info (name / IP / status) | ✅ |
| FR-05 Send single & multiple files | ✅ |
| FR-06 Accept / reject + receive folder | ✅ |
| FR-07 Drag & drop | ✅ |
| FR-08 Progress (name, size, %, speed, ETA) | ✅ |
| FR-09 Transfer queue (sequential) | ✅ |
| FR-10 Completion summary | ✅ files / bytes / avg speed / duration |
| FR-11 Failure handling + retry | ✅ (resume = future, per PRD) |
| NFR-01 Gigabit performance | ✅ 1 MiB buffers, raw TCP streaming |
| NFR-02 Integrity (SHA-256) | ✅ streamed checksum, verified before keep |
| NFR-03 Low CPU | ✅ async I/O, throttled UI updates |
| NFR-04 ≤ 3 clicks to transfer | ✅ drop → accept |
| NIR-01..07 Non-invasive | ✅ no registry / firewall rules / services; auto cleanup on exit |

### Known v1 limitations
- Sends individual files (folders are skipped with a notice) — folder/recursive support is a
  candidate for v2, alongside transfer **resume** (already flagged as future in the PRD).
- One active peer at a time (the direct-cable scenario), which is by design.
