namespace StubOdeme.Web;

/// <summary>The single static page served at GET /. No external assets.</summary>
public static class IndexPage
{
    public const string Html = """
        <!DOCTYPE html>
        <html lang="tr">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <title>Ödeme Servisi (stub)</title>
          <style>
            body { font-family: system-ui, sans-serif; max-width: 32rem; margin: 3rem auto; padding: 0 1rem; color: #1f2933; }
            button { font-size: 1rem; padding: 0.6rem 1.2rem; border: 1px solid #1f2933; border-radius: 6px; background: #fff; cursor: pointer; }
            button:disabled { opacity: 0.5; cursor: default; }
            #sonuc { margin-top: 1rem; min-height: 1.5rem; }
          </style>
        </head>
        <body>
          <h1>Ödeme Servisi (stub)</h1>
          <p>Bu sayfa sahte bir ödeme isteği gönderir. Gerçek bir ödeme işlemi yapılmaz.</p>
          <button id="pay" type="button">Ödeme yap</button>
          <p id="sonuc" role="status"></p>
          <script>
            const btn = document.getElementById('pay');
            const out = document.getElementById('sonuc');
            btn.addEventListener('click', async () => {
              btn.disabled = true;
              out.textContent = 'İşleniyor...';
              try {
                const r = await fetch('/api/pay', { method: 'POST' });
                const body = await r.json().catch(() => ({}));
                out.textContent = r.ok
                  ? 'Ödeme onaylandı.'
                  : 'Ödeme reddedildi (' + r.status + '): ' + (body.error ?? 'bilinmeyen hata');
              } catch (e) {
                out.textContent = 'Bağlantı hatası, lütfen tekrar deneyin.';
              } finally {
                btn.disabled = false;
              }
            });
          </script>
        </body>
        </html>
        """;
}
