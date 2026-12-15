# SyncCast — Çoklu Cihaz Senkron Ses Yayın & Çoklu Çıkış Sistemi

**SyncCast**, tek bir bilgisayardan çalan film, video veya müziği **aynı anda çok sayıda Bluetooth kulaklığa** düşük gecikmeyle ve dudak senkronu (lip-sync) bozulmadan ulaştırmak için geliştirilmiş, harici sürücü ve harici kütüphane gerektirmeyen bir **gerçek zamanlı ses mühendisliği projesidir**.

---

## 1. Problem Tanımı: Bilgisayarlar Neden Çoklu Bluetooth Kulaklık Desteklemez?

Kütüphane veya ortak alanlarda birden fazla kişinin tek bir bilgisayardan film izlemek istemesi durumunda üç temel donanım/sistem kısıtı ortaya çıkar:

1. **İşletim Sistemi Ses Yönlendirme Kısıtı:** Windows varsayılan olarak sistem sesini tek bir çıkış cihazına (*default render endpoint*) gönderir.
2. **Classic Bluetooth (A2DP) Donanım Sınırı:** Çoğu dizüstü bilgisayardaki Bluetooth radyo çipi ve Windows A2DP yığını, aynı anda 2'den fazla yüksek kaliteli ses akışını kararlı biçimde taşıyamaz.
3. **Gecikme (Latency) ve Saat Sapması (*Clock Drift*):** Farklı Bluetooth kulaklıkların dahili DSP/kodek gecikmeleri (60 ms – 250 ms) ve donanım osilatör frekansları birbirinden farklıdır. Eş zamanlı başlatılan akışlar kısa sürede dudak senkronunu kaybeder veya tampon taşması/boşalması nedeniyle cızırdar.

---

## 2. Çift Motorlu Mühendislik Mimarisi

SyncCast bu problemi tek uygulamada birleşen **iki paralel motor** ile çözer:

```mermaid
flowchart LR
    PC["Windows Sistem Sesi (Film / Tarayıcı / VLC)"] --> WASAPI["Native WASAPI Loopback (48 kHz Stereo + Keep-Alive)"]
    WASAPI --> DSP["DSP & Master Gain + 1 Hz Lip-Sync Kalibrasyon"]
    DSP --> ADPCM["IMA-ADPCM 4:1 / PCM16 Paketleyici (20 ms)"]
    ADPCM --> WSHUB["ASP.NET Core WebSocket Hub (/ws/listen)"]
    WSHUB --> P1["Telefon 1 → BT Kulaklık 1 (Web Audio + PI Drift)"]
    WSHUB --> P2["Telefon 2 → BT Kulaklık 2 (Web Audio + PI Drift)"]
    WSHUB --> PN["Telefon N → BT Kulaklık N (10+ Eşzamanlı)"]
    DSP --> ROUTER["Engine 2: Multi-Device WASAPI Router (PI Resampler + Delay)"]
    ROUTER --> DEV2["Ek Yerel Çıkış (Kablolu / USB / 2. BT Dongle)"]
```

### Engine 1 — Yerel Ağ / Hotspot Üzerinden Sınırsız Cihaz Yayını (Ana Motor)
* Herkes kendi Bluetooth kulaklığını **kendi telefonuna** bağlar.
* Bilgisayar ekranındaki çevrimdışı **QR kodu** kamerayla okutulur; uygulama indirmeden tarayıcıdan dinlemeye başlanır.
* İnternet bağlantısı gerekmez — kütüphane Wi-Fi'ı cihazlar arası iletişimi engelliyorsa bilgisayarın kendi **Windows Mobil Etkin Nokta (Hotspot)** özelliği açılır.
* Bluetooth donanım limitine takılmadan **10+ kişiye** eşzamanlı yayın yapılabilir.

### Engine 2 — Çoklu Yerel Çıkış Yönlendirici (Bonus Motor)
* Bilgisayara doğrudan bağlı ikinci bir ses çıkışı (kablolu kulaklık, USB kulaklık veya harici USB Bluetooth dongle) varsa, Windows WASAPI Render API üzerinden paralel ses yönlendirilir.
* Cihaz başına bağımsız ses düzeyi (`0–200%`), donanım gecikme eşitleme (`0–400 ms`) ve PI kontrollü saat sapması telafisi uygular.

---

## 3. Teknik Bileşenler ve Mühendislik Detayları

### 3.1. Sıfır Bağımlılıklı Native WASAPI Loopback (`Audio/WasapiInterop.cs`, `Audio/AudioEngine.cs`)
* Harici sanal ses sürücüsü veya üçüncü parti NuGet kütüphanesi kullanmadan doğrudan Windows Core Audio COM arayüzlerine (`IMMDeviceEnumerator`, `IAudioClient`, `IAudioCaptureClient`, `IAudioRenderClient`) bağlanır.
* **Sessizlik Koruyucu Pompa (*Silent Keep-Alive*):** Windows WASAPI Loopback modunda sessizlik anlarında paket akışını durdurur. SyncCast aynı çıkışta sessiz bir paylaşım akışı açarak 20 ms'lik kesintisiz zamanlama sağlar.
* **Çok Formatlı Dönüştürücü:** 44.1 kHz / 48 kHz / 96 kHz, Mono / Stereo / 5.1-7.1, IEEE Float32 / PCM16 / PCM24 / PCM32 cihaz formatlarını sürekli doğrusal yeniden örnekleme ile kanonik **48 kHz Stereo** akışa çevirir.

### 3.2. Özel Stereo IMA-ADPCM 4:1 Kodeği (`Dsp/ImaAdpcmCodec.cs`)
* Her 20 ms'lik ses çerçevesi (960 stereo örnek = 3.840 bayt ham PCM16) **967 bayta** sıkıştırılır (**3.97x sıkıştırma**, ~%74.8 bant genişliği tasarrufu, ~396 kbps).
* Her paket kendi başlangıç tahmincisini (`predL`, `predR`) ve adım indeksini (`idxL`, `idxR`) taşıdığı için Wi-Fi paket kayıplarında hata bir sonraki pakete taşınmaz (*packet-loss resilient*).
* Ölçülen döngüsel sinyal-gürültü oranı: **44.34 dB SNR**. İstenirse kontrol panelinden canlı olarak **PCM16 (Kayıpsız)** moda geçilebilir.

### 3.3. 24 Baytlık İkili Paket Protokolü (`Dsp/AudioPacketBuilder.cs`)

| Bayt Aralığı | Tip | Açıklama |
| :--- | :--- | :--- |
| `0..1` | `uint16` | Sabit imza `0x5343` (`"SC"`) |
| `2` | `uint8` | Paket tipi (`0x01` = Ses çerçevesi) |
| `3` | `uint8` | Kodek (`1` = IMA-ADPCM, `2` = PCM16) |
| `4..7` | `uint32` | Monotonik sıra numarası (kayıp paket tespiti) |
| `8..15` | `int64` | Yüksek çözünürlüklü sunucu zaman damgası (µs) |
| `16..19` | `uint32` | Örnekleme hızı (`48000`) |
| `20..21` | `uint16` | Çerçeve örnek sayısı (`960`) |
| `22..23` | `uint16` | Bayraklar (`bit 0` = 1 Hz senkron kalibrasyon tıkı) |
| `24..N` | `byte[]` | Sıkıştırılmış veya ham stereo ses verisi |

### 3.4. Saat Senkronizasyonu ve PI Clock-Drift Telafisi (`wwwroot/js/audio-engine.js`)
* **Cristian Algoritması + Min-RTT Filtresi:** İstemci periyodik `sync_ping`/`sync_pong` mesajlarıyla en düşük gecikmeli son 10 örnek üzerinden ağ RTT ve saat farkını hesaplar; RFC 3550 formülüyle anlık *jitter* ölçer.
* **PI Geri Beslemeli Hız Kontrolcüsü:** Tampon doluluk hatası (`errMs = bufferedMs - targetMs`) bir Oransal-İntegral (PI) kontrolcüden geçirilerek `AudioBufferSourceNode.playbackRate` değeri `[0.992, 1.008]` aralığında mikroskobik düzeyde ayarlanır. İnsan kulağının perde değişimini algılayamayacağı bu düzeltme sayesinde saatler süren filmlerde dahi ses kayması veya çıtırtı oluşmaz.
* **HTTP Üzerinden Tam Uyum:** `AudioWorklet` gibi HTTPS zorunlu kılan API'ler yerine standart `AudioBufferSourceNode` zamanlaması kullanıldığı için yerel ağda sertifika uyarısı olmadan tüm iOS Safari ve Android Chrome tarayıcılarında doğrudan çalışır.

### 3.5. Çevrimdışı ISO/IEC 18004 QR Kod Üreteci (`wwwroot/js/qr.js`)
* Harici CDN kullanmadan GF(256) Reed-Solomon hata düzeltme (Seviye M, Sürüm 1–6) ve en düşük ceza puanlı maske seçimi ile tarayıcıda anında vektörel SVG QR kod üretir.

---

## 4. Hızlı Kullanım Rehberi (Kütüphane Senaryosu)

1. **Güvenlik Duvarı İzni (İlk Seferde 1 Kez):**
   Klasördeki `Firewall_Izin_Ver.bat` dosyasına çift tıklayıp yönetici izni verin. Bu işlem arkadaşlarının telefonlarının bilgisayarındaki `5858` portuna bağlanabilmesini sağlar.
2. **Ağ Hazırlığı:**
   * Bilgisayar ve telefonlar aynı Wi-Fi ağındaysa doğrudan devam edebilirsiniz.
   * **Kütüphane / Üniversite Wi-Fi'ında bağlantı engelleniyorsa:** Windows Ayarları → *Ağ ve İnternet* → **Mobil Etkin Nokta (Hotspot)** açın ve arkadaşların telefonlarını bilgisayarın ağına bağlayın.
3. **SyncCast'i Başlatın:**
   `Baslat.bat` dosyasına çift tıklayın. Tarayıcıda **SyncCast Kontrol Paneli** (`http://localhost:5858`) otomatik açılacaktır.
4. **QR Kodu Okutun:**
   Paneldeki ağ listesinden Wi-Fi veya Hotspot IP'nizi seçin. Arkadaşlarınız kamerayla QR kodu okutup **"Dinlemeye Başla"** butonuna bastığında sesi kendi Bluetooth kulaklıklarından anında duyacaktır.
5. **Dudak Senkronu (Lip-Sync) İnce Ayarı:**
   Kontrol panelinden **"Senkron Testi"** modunu açın. Bilgisayar ekranındaki top orta çizgiye değdiğinde telefonlardan gelen tık sesiyle tam çakışana kadar herkes kendi telefonundaki `±ms` kaydırıcısını ayarlayabilir (ayarlar telefonda otomatik hatırlanır).
6. **Sistemi Komple Kapatma & Eski Hale Dönme:**
   * Kontrol panelinin sağ üstündeki **"Sistemi Komple Kapat"** butonuna basarak tüm Windows ses kancalarını, bağlı dinleyicileri ve yerel sunucuyu tek tıkla kapatabilirsin.
   * Ek olarak port `5858` güvenlik duvarı kuralını da kaldırıp bilgisayarı hiç dokunulmamış haline döndürmek için `Kapat_ve_Temizle.bat` dosyasını çalıştırabilirsin. SyncCast sisteme hiçbir sanal ses sürücüsü, Windows servisi veya kayıt defteri girdisi kurmaz.

---

## 5. Proje Klasör Yapısı

```text
SyncCast/
├── SyncCast.csproj              # .NET 10 ASP.NET Core (Sıfır NuGet bağımlılığı)
├── Program.cs                   # HTTP/WebSocket sunucusu & REST API
├── Baslat.bat                   # Tek tıkla derle ve başlat
├── Firewall_Izin_Ver.bat        # TCP 5858 güvenlik duvarı kuralı
├── Models/
│   └── SyncModels.cs            # Telemetri, cihaz ve durum modelleri
├── Audio/
│   ├── WasapiInterop.cs         # Doğrudan Windows Core Audio COM tanımları
│   ├── WasapiDeviceCatalog.cs   # Aktif ses çıkış cihazı tarayıcı
│   ├── AudioEngine.cs           # WASAPI Loopback + Test/Kalibrasyon üreteci
│   └── MultiDeviceRouter.cs     # Engine 2: Çoklu yerel çıkış yönlendirici
├── Dsp/
│   ├── ImaAdpcmCodec.cs         # Özel Stereo IMA-ADPCM 4:1 kodeği
│   └── AudioPacketBuilder.cs    # 24 baytlık ikili paketleyici
├── Streaming/
│   ├── BroadcastHub.cs          # Çoklu WebSocket yayını + HTTP WAV akışı
│   └── NetworkDiscovery.cs      # Hotspot & Wi-Fi IP keşfi
└── wwwroot/
    ├── index.html               # Bilgisayar Host Kontrol & Telemetri Paneli
    ├── listen.html              # Mobil Dinleyici Arayüzü
    ├── css/style.css            # Çevrimdışı koyu stüdyo arayüz stili
    └── js/
        ├── qr.js                # Çevrimdışı ISO/IEC 18004 QR üreteci
        ├── audio-engine.js      # Web Audio senkron motoru & ADPCM çözücü
        ├── host.js              # Osiloskop, grafik ve kontrol paneli mantığı
        └── listener.js          # Mobil dinleyici kontrolleri & EQ
```

---

## 6. Doğrulama Sonuçları

Geliştirme sonrası otomatik doğrulama testinde elde edilen gerçek ölçümler:

* **IMA-ADPCM 4:1 Döngüsel Kalite:** `44.34 dB SNR`, `3.97x` sıkıştırma oranı (48 kHz Stereo)
* **QR Kod Standart Doğrulaması:** Versiyon 2–5 boyunca BCH format eşliği, Reed-Solomon GF(256) sendrom = `0` ve tam metin geri-çözümleme doğrulandı
* **Eşzamanlı Çoklu Yayın:** 3 eşzamanlı WebSocket istemcide sıfır paket kaybı ile C# kodlayıcı ↔ JS çözücü bit-uyumlu doğrulama ve canlı `IMA-ADPCM ↔ PCM16` geçişi
* **Yedek Akış & Kalibrasyon:** 1 Hz senkron darbe işaretçisi, 20 Hz Host telemetri WebSocket akışı ve kesintisiz HTTP WAV (`/stream/live.wav`) akışı doğrulandı
* **Canlı Donanım Yakalama:** Windows WASAPI Loopback üzerinden 48 kHz 2 kanal aktif ses yakalama doğrulandı
