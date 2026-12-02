import { useEffect, useState } from 'react';
import { api, ApiError } from '../api';

/**
 * 音箱从哪里取歌。
 *
 * 这个地址只有一件事要求：能被音箱打开。所以默认值不靠猜——直接拿浏览器此刻用的地址填上，
 * 因为浏览器是唯一确知"用户是从哪个地址访问进来的"的一方。人在外面配家里的环境时，
 * 把这里改成局域网地址即可，改完立刻生效，不用重启。
 */
export function AddressCard({ onLight }: { onLight?: (l: 'ok' | 'warn') => void }) {
  const [saved, setSaved] = useState('');
  const [draft, setDraft] = useState('');
  const [busy, setBusy] = useState(false);
  const [note, setNote] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const here = typeof window !== 'undefined' ? window.location.origin : '';

  useEffect(() => {
    api.publicURL().then((r) => {
      setSaved(r.url);
      setDraft(r.url || here);
      onLight?.(r.ok ? 'ok' : 'warn');
    }).catch(() => { setDraft(here); });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const save = async (value: string) => {
    setBusy(true);
    setError(null);
    setNote(null);
    try {
      const r = await api.setPublicURL(value);
      setSaved(r.url);
      setDraft(r.url);
      setNote('已保存，下一首歌就按这个地址取。');
      onLight?.('ok');
    } catch (e) {
      setError((e as ApiError).message);
      onLight?.('warn');
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="addr-card">
      <div>
        <b>音箱从哪里取歌</b>
        <small>
          音箱会打开这个地址来拿音频。填错了不会报错，只会表现为音箱答应了却不出声。
        </small>
      </div>
      <label className="field">
        <span>音箱能打开的地址</span>
        <input value={draft} onChange={(e) => setDraft(e.target.value)} placeholder="http://192.168.1.10:18561" spellCheck={false} />
      </label>
      <div className="addr-actions">
        <button className="btn btn-small btn-primary" onClick={() => save(draft)} disabled={busy || !draft.trim()}>
          {busy ? '保存中…' : '保存'}
        </button>
        {here && here !== draft && (
          <button className="btn btn-small btn-quiet" onClick={() => { setDraft(here); save(here); }} disabled={busy}>
            用当前访问地址（{here}）
          </button>
        )}
        {saved && (
          <button className="btn btn-small btn-quiet" onClick={async () => {
            try { const r = await api.clearPublicURL(); setSaved(r.url); setDraft(r.url || here); setNote('已清空，回到配置文件里的值。'); }
            catch (e) { setError((e as ApiError).message); }
          }} disabled={busy}>清空</button>
        )}
      </div>
      {note && <small className="addr-note">{note}</small>}
      {error && <small className="addr-error">{error}</small>}
      <small className="addr-help">
        在同一个局域网：填这台 NAS 的地址，例如 <code>192.168.200.99:18561</code>。<br />
        人在外面、要给家里人用：把这里改成<b>局域网地址</b>；反过来在外网用时，
        填<b>反向代理后的完整网址</b>，并且那个地址要能从公网访问到 TrackFerry。
      </small>
    </section>
  );
}
