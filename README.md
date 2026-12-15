<div align="center">

<img src="docs/images/hero-banner.jpg" alt="SyncCast — Multi-Device Synchronized Audio Hub" width="100%" />

<br />

<h1>🎧 SyncCast</h1>

<p>
  <strong>Tek bilgisayardan sınırsız Bluetooth kulaklığa, düşük gecikmeli ve dudak senkronlu gerçek zamanlı ses yayın merkezi.</strong>
</p>

<p>
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 10" />
  <img src="https://img.shields.io/badge/Windows-WASAPI%20Native-0078D6?style=for-the-badge&logo=windows&logoColor=white" alt="Windows WASAPI" />
  <img src="https://img.shields.io/badge/NuGet%20Bağımlılığı-0-10B981?style=for-the-badge" alt="Zero Dependencies" />
  <img src="https://img.shields.io/badge/Kodek-IMA--ADPCM%204%3A1-0EA5E9?style=for-the-badge" alt="IMA-ADPCM 4:1" />
  <img src="https://img.shields.io/badge/Kalite-44.34%20dB%20SNR-22D3EE?style=for-the-badge" alt="44.34 dB SNR" />
  <img src="https://img.shields.io/badge/Ağ-Çevrimdışı%20Hotspot%20%2B%20QR-F59E0B?style=for-the-badge" alt="Offline Hotspot QR" />
</p>

<p>
  <a href="#-neden-synccast">Neden SyncCast?</a> •
  <a href="#-öne-çıkan-özellikler">Özellikler</a> •
  <a href="#-arayüz-ve-deneyim">Arayüz</a> •
  <a href="#-çift-motorlu-mimari">Mimari</a> •
  <a href="#-hızlı-kurulum-ve-kütüphane-modu">Kurulum</a> •
  <a href="#-mühendislik-matematiği">Mühendislik</a> •
  <a href="#-doğrulama-ve-ölçümler">Testler</a>
</p>

</div>

---

## 🎯 Neden SyncCast?

Kütüphanede, yurtta veya seyahatte arkadaşlarınla aynı bilgisayardan film izlemek istediğinde klasik Bluetooth donanımları tek bir kulaklıkta tıkanır. **SyncCast**, harici sanal ses sürücüsü veya mobil uygulama kurulumu gerektirmeden bu fiziksel engeli yazılım ve ağ mühendisliğiyle aşar.

| Kriter | Standart PC Bluetooth (A2DP) | 🎧 SyncCast |
| :--- | :---: | :---: |
| **Aynı anda bağlanan Bluetooth kulaklık** | Genellikle 1 (nadiren 2) | **10+ eşzamanlı cihaz** |
| **Arkadaşların telefonuna uygulama kurulumu** | — | **Gerekmez (QR + Tarayıcı)** |
| **Kütüphane / İnternetsiz Hotspot uyumu** | ❌ | **✅ %100 Çevrimdışı (0 CDN)** |
| **Kişisel dudak senkronu (Lip-Sync ±ms)** | ❌ Sabit donanım gecikmesi | **✅ Kişi bazlı `-200 / +350 ms`** |
| **Uzun filmde saat sapması (*Clock Drift*)** | ⚠️ Ses kayması / kopma | **✅ PI Kontrollü otomatik telafi** |
| **Kişisel ses seviyesi & EQ** | ❌ Ortak seviye | **✅ Herkese bağımsız ses & 4 EQ** |
| **Bilgisayarda sanal sürücü / servis izi** | — | **✅ 0 sürücü, 0 servis, tek tıkla sıfırlama** |

---

## ✨ Öne Çıkan Özellikler

<table>
  <tr>
    <td width="50%" valign="top">
      <h3>🔊 Sürücüsüz Native WASAPI Loopback</h3>
      Doğrudan Windows Core Audio COM arayüzleriyle (<code>IAudioClient</code>, <code>IAudioCaptureClient</code>) Netflix, YouTube, VLC veya oyun seslerini <strong>48 kHz Stereo</strong> olarak yakalar. Sessiz <em>keep-alive</em> pompası sayesinde duraklatma anlarında dahi bağlantı kopmaz.
    </td>
    <td width="50%" valign="top">
      <h3>📱 QR Kod ile Saniyeler İçinde Katılım</h3>
      Harici internet bağlantısı olmadan tarayıcıda üretilen <strong>ISO/IEC 18004</strong> QR kodu telefon kamerasıyla okutulur. Arkadaşların kendi kulaklıklarını kendi telefonlarına bağlayıp tek dokunuşla dinlemeye başlar.
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <h3>⚡ Özel Stereo IMA-ADPCM 4:1 Kodeği</h3>
      Sıfırdan yazılmış 4:1 DSP sıkıştırma motoru Wi-Fi trafiğini <strong>%74.8</strong> azaltır (~396 kbps). Her 20 ms'lik paket bağımsız çözülebildiği için paket kaybı sonraki çerçeveleri bozmaz. İstenirse canlı olarak kayıpsız <strong>PCM16</strong>'ya geçilebilir.
    </td>
    <td width="50%" valign="top">
      <h3>⏱️ Görsel Dudak Senkronu &amp; PI Telafi</h3>
      Bilgisayar ekranındaki 1 Hz görsel-işitsel kalibrasyon topu ile herkes kendi Bluetooth kulaklığının gecikmesini milisaniye hassasiyetinde hizalar. PI hız kontrolcüsü saatler süren filmlerde bile kaymayı sıfırlar.
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <h3>🔀 Engine 2: Çoklu Yerel Çıkış Yönlendirici</h3>
      Bilgisayara doğrudan bağlı ikinci bir kulaklık (kablolu, USB veya harici BT dongle) varsa paralel WASAPI çıkışı verir; cihaz başına bağımsız ses, donanım gecikme eşitleme (<code>0–400 ms</code>) ve drift koruması sunar.
    </td>
    <td width="50%" valign="top">
      <h3>🔒 Yerel Ağ Güvenlik Kalkanı &amp; Sıfır İz</h3>
      Kontrol paneli ve yönetim API'leri <strong>yalnızca <code>localhost</code></strong>'tan erişilebilir; dinleme akışı ise QR koduna gömülü 6 haneli kriptografik <strong>Oda PIN</strong>'i ve brute-force korumasıyla güvence altındadır. <code>Kapat_ve_Temizle.bat</code> ile bilgisayar tek tıkla 0 izle eski haline döner.
    </td>
  </tr>
</table>

---

## 🖥️ Arayüz ve Deneyim

<div align="center">
  <img src="docs/images/ui-showcase.jpg" alt="SyncCast Kontrol Paneli ve Mobil Dinleyici Arayüzü" width="96%" />
  <p><sub><em>Sol: Canlı osiloskop, stereo VU metreler, telemetri grafiği ve çevrimdışı QR kodlu Host Kontrol Paneli · Sağ: Bağımsız ses, EQ ve ±ms lip-sync ayarlı mobil tarayıcı istemcisi.</em></sub></p>
</div>

---

## 🏗️ Çift Motorlu Mimari

SyncCast tek bir .NET 10 çalıştırılabilir dosyası içinde **iki paralel gerçek zamanlı ses motorunu** koordine eder:

```mermaid
flowchart LR
    classDef source fill:#0f172a,stroke:#38bdf8,stroke-width:2px,color:#f8fafc
    classDef core fill:#0c192c,stroke:#10b981,stroke-width:2px,color:#f8fafc
    classDef net fill:#131c2c,stroke:#22d3ee,stroke-width:2px,color:#f8fafc
    classDef client fill:#182336,stroke:#a78bfa,stroke-width:2px,color:#f8fafc
    classDef router fill:#1e1b2e,stroke:#f59e0b,stroke-width:2px,color:#f8fafc

    PC["🎬 Windows Sistem Sesi<br/>(Film / YouTube / VLC / Oyun)"]:::source
    WASAPI["🎙️ Native WASAPI Loopback<br/>48 kHz Stereo · Keep-Alive"]:::core
    DSP["🎛️ DSP Pipeline<br/>Master Gain · Limiter · 1 Hz Sync"]:::core
    ADPCM["📦 IMA-ADPCM 4:1 / PCM16<br/>24B Header + 20 ms Paket"]:::net
    WSHUB["🌐 ASP.NET Core Hub<br/>WebSocket + HTTP WAV + NTP Sync"]:::net

    P1["📱 Telefon 1 → 🎧 BT Kulaklık 1<br/>Web Audio · PI Drift · ±ms Sync"]:::client
    P2["📱 Telefon 2 → 🎧 BT Kulaklık 2<br/>Web Audio · PI Drift · ±ms Sync"]:::client
    PN["📱 Telefon N → 🎧 BT Kulaklık N<br/>(10+ Eşzamanlı Dinleyici)"]:::client

    ROUTER["🔀 Engine 2: Multi-Device Router<br/>PI Adaptive Resampler + Delay"]:::router
    DEV2["🎧 Ek Yerel Çıkış<br/>(Kablolu / USB / 2. BT Adaptör)"]:::router

    PC --> WASAPI --> DSP
    DSP --> ADPCM --> WSHUB
    WSHUB --> P1
    WSHUB --> P2
    WSHUB --> PN
    DSP --> ROUTER --> DEV2
```

---

## 🚀 Hızlı Kurulum ve Kütüphane Modu

> [!IMPORTANT]
> **Gereksinim:** Yalnızca Windows 10/11 ve [.NET 10 SDK](https://dotnet.microsoft.com/) (harici NuGet paketi, Python veya sanal ses sürücüsü gerekmez).

### 1️⃣ İlk Seferde Güvenlik Duvarı İzni (1 Kez)
Klasördeki `Firewall_Izin_Ver.bat` dosyasına çift tıklayıp yönetici izni ver. Bu işlem arkadaşlarının telefonlarının bilgisayarındaki `TCP 5858` portuna bağlanmasına izin verir.

### 2️⃣ SyncCast'i Başlat
`Baslat.bat` dosyasına çift tıkla. Uygulama otomatik olarak derlenir/başlar ve tarayıcıda **Kontrol Paneli** (`http://localhost:5858`) açılır.

### 3️⃣ Kütüphanede Bağlan & Senkronla
> [!TIP]
> **Kütüphane / Üniversite Wi-Fi İpucu:** Ortak Wi-Fi ağı cihazlar arası yerel bağlantıyı (*client isolation*) engelliyorsa Windows **Ayarlar → Ağ ve İnternet → Mobil Etkin Nokta (Hotspot)** açıp arkadaşlarını bilgisayarına bağla. SyncCast Hotspot arayüzünü (`192.168.137.x`) otomatik algılayıp QR koda yerleştirir — **internet olmadan sıfır kopmayla çalışır**.

1. Arkadaşların ekrandaki **QR kodu** kamerayla okutup **"Dinlemeye Başla"** butonuna basar.
2. Gerekirse panelden **"Senkron Testi"** modunu aç: ekrandaki top orta çizgiye değdiğinde tık sesiyle tam örtüşene kadar herkes kendi telefonundaki `±ms` kaydırıcısını ayarlar (ayar telefonda saklanır).

### 4️⃣ Sistemi Komple Kapatma & Hiç Kurulmamış Gibi Sıfırlama
> [!NOTE]
> SyncCast bilgisayarına hiçbir Windows servisi, sanal sürücü veya kayıt defteri girdisi kurmaz.

* **Hızlı Kapatma:** Panelin sağ üstündeki kırmızı **"Sistemi Komple Kapat"** butonuna tıkla — tüm ses kancaları, telefon bağlantıları ve sunucu anında kapanır.
* **Tam Temizlik:** `Kapat_ve_Temizle.bat` dosyasını çalıştırdığında varsa açık süreç sonlandırılır ve `TCP 5858` güvenlik duvarı kuralı da silinerek sistem **%100 eski haline** döner.

---

## 🔬 Mühendislik Matematiği

<details>
<summary><strong>📐 Saat Senkronizasyonu, Jitter, PI Drift Kontrolcüsü ve İkili Paket Protokolü (Detayları Aç)</strong></summary>

<br />

### 1. NTP Benzeri Saat Senkronizasyonu (Cristian Algoritması + Min-RTT Filtresi)
İstemci periyodik `sync_ping` ($t_0$) gönderir; sunucu kendi yüksek çözünürlüklü monotonik saatini ($T_{\text{srv}}$) `sync_pong` ile döndürür. İstemci $t_1$ anında yanıtı aldığında:

$$\text{RTT} = t_1 - t_0, \qquad \Delta_{\text{clock}} = T_{\text{srv}} - \left(t_0 + \frac{\text{RTT}}{2}\right)$$

Son 10 örneğin yalnızca **en düşük RTT**'li ölçümü tutularak asimetrik Wi-Fi kuyruk gecikmeleri elenir.

### 2. RFC 3550 Paketler Arası Jitter Tahmini

$$J_i = J_{i-1} + \frac{|(A_i - A_{i-1}) - (S_i - S_{i-1})| - J_{i-1}}{16}$$

Hedef tampon boyutu otomatik olarak $B_{\text{target}} = B_{\text{base}} + \min(60,\, 2.2 \cdot J_i) + \text{LipSync}_{\text{ms}}$ şeklinde uyarlanır.

### 3. PI Geri Beslemeli Clock-Drift Telafisi
Her 20 ms pakette tampon hatası $e_k = B_{\text{now}} - B_{\text{target}}$ hesaplanır ve `AudioBufferSourceNode.playbackRate` değeri insan kulağının perde değişimini fark edemeyeceği dar bantta ayarlanır:

$$r_k = \text{clamp}\Big(1 + K_p \cdot e_k + K_i \cdot \sum e_j,\; 0.992,\; 1.008\Big)$$

Bu sayede iki farklı kristal osilatöre sahip bilgisayar ve telefon saatler boyu çıtırtısız ve kaymasız kalır.

### 4. 24 Baytlık İkili WebSocket Paket Yapısı (`0x5343`)

| Bayt | Tip | İçerik |
| :--- | :--- | :--- |
| `0..1` | `uint16` | Sabit paket imzası `0x5343` (`"SC"`) |
| `2` | `uint8` | Paket tipi (`0x01` = Ses çerçevesi) |
| `3` | `uint8` | Kodek (`1` = IMA-ADPCM 4:1, `2` = PCM16) |
| `4..7` | `uint32` | Monotonik sıra numarası (kayıp paket tespiti) |
| `8..15` | `int64` | Sunucu zaman damgası (µs) |
| `16..19` | `uint32` | Örnekleme hızı (`48000` Hz) |
| `20..21` | `uint16` | Çerçeve örnek sayısı (`960` = 20 ms) |
| `22..23` | `uint16` | Bayraklar (`bit 0` = 1 Hz senkron kalibrasyon tıkı) |
| `24..N` | `byte[]` | Bağımsız çözülebilir IMA-ADPCM veya PCM16 yükü |

</details>

---

## 📊 Doğrulama ve Ölçümler

Tüm ses, sıkıştırma, QR ve çoklu ağ hattı otomatik uçtan uca testlerle doğrulanmıştır:

| Test Kalemi | Ölçülen Sonuç | Durum |
| :--- | :--- | :---: |
| **Derleme (Release / .NET 10)** | `0 Uyarı`, `0 Hata`, `0 Harici NuGet` | ✅ |
| **IMA-ADPCM 4:1 Döngüsel Kalite** | **44.34 dB SNR** · **3.97x** sıkıştırma (~396 kbps) | ✅ |
| **ISO/IEC 18004 QR Kod Doğrulama** | V2–V5 BCH format eşliği + Reed-Solomon sendrom = `0` | ✅ |
| **Eşzamanlı Çoklu Yayın (WebSocket)** | 3 paralel istemcide C# → JS bit-uyumlu çözümleme + canlı kodek geçişi | ✅ |
| **Senkron Kalibrasyon & Yedek Akış** | 1 Hz darbe işaretçisi + 20 Hz Host telemetrisi + `/stream/live.wav` | ✅ |
| **Canlı Donanım & Temiz Kapanış** | 48 kHz Stereo WASAPI Loopback + `host_shutdown` ile temiz süreç çıkışı | ✅ |

---

## 📁 Proje Yapısı

```text
SyncCast/
├── SyncCast.csproj              # .NET 10 ASP.NET Core (Sıfır NuGet bağımlılığı)
├── Program.cs                   # HTTP/WebSocket sunucusu, REST API & temiz kapanış
├── Baslat.bat                   # Tek tıkla başlatma
├── Firewall_Izin_Ver.bat        # TCP 5858 güvenlik duvarı kuralı
├── Kapat_ve_Temizle.bat         # Tam kapatma + güvenlik duvarı sıfırlama (0 iz)
├── Audio/
│   ├── WasapiInterop.cs         # Doğrudan Windows Core Audio COM tanımları
│   ├── WasapiDeviceCatalog.cs   # Aktif ses çıkış cihazı tarayıcı
│   ├── AudioEngine.cs           # WASAPI Loopback + Stereo Test / Kalibrasyon motoru
│   └── MultiDeviceRouter.cs     # Engine 2: Çoklu yerel çıkış yönlendirici
├── Dsp/
│   ├── ImaAdpcmCodec.cs         # Özel Stereo IMA-ADPCM 4:1 kodeği
│   └── AudioPacketBuilder.cs    # 24 baytlık ikili paketleyici
├── Streaming/
│   ├── BroadcastHub.cs          # Çoklu WebSocket yayını + HTTP WAV akışı
│   ├── NetworkDiscovery.cs      # Hotspot & Wi-Fi IP keşfi
│   └── SecurityGuard.cs         # Localhost admin kilidi + 6 haneli PIN + rate-limit
├── docs/images/                 # README banner ve arayüz vitrin görselleri
└── wwwroot/
    ├── index.html               # Bilgisayar Host Kontrol & Telemetri Paneli
    ├── listen.html              # Mobil Dinleyici Arayüzü
    ├── css/style.css            # Çevrimdışı koyu stüdyo teması
    └── js/
        ├── qr.js                # Çevrimdışı ISO/IEC 18004 QR üreteci
        ├── audio-engine.js      # Web Audio senkron motoru & ADPCM çözücü
        ├── host.js              # Osiloskop, grafik ve kontrol paneli mantığı
        └── listener.js          # Mobil dinleyici kontrolleri & 4 hazır EQ
```

---

<div align="center">
  <sub><strong>SyncCast</strong> · Gerçek zamanlı ses mühendisliği, sıfır bağımlılık, sınırsız ortak dinleme.</sub>
</div>
