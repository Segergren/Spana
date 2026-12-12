import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Loader2, Trash2 } from 'lucide-react';
import { api, type AppSettings, type SettingsPatch } from '../lib/api';
import { useLiveSubtitles } from './LiveSubtitles';
import Field from './Field';

export default function SubtitleSettings({
  settings,
  save,
}: {
  settings: AppSettings;
  save: (patch: SettingsPatch) => Promise<void>;
}) {
  const qc = useQueryClient();
  const { languages, common, on, setOn, language } = useLiveSubtitles();
  const [key, setKey] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const saved = settings.sonioxKey;

  const saveKey = async (value: string) => {
    setBusy(true);
    setError(undefined);
    try {
      qc.setQueryData(['bootstrap'], await api.saveSonioxKey(value));
      setKey('');
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="rounded-2xl bg-white/[0.04] p-6">
      <h2 className="text-lg font-semibold">Live subtitles</h2>
      <p className="mb-5 mt-1 text-xs text-muted">
        Writes out what is said and translates it as you watch, with Soniox. While subtitles are on,
        the sound of what you watch goes to Soniox with your own API key.
      </p>
      <div className="flex flex-col gap-5">
        <Field
          label="Soniox API key"
          hint={
            error ? (
              <span className="text-error">{error}</span>
            ) : (
              'Checked with Soniox before it is saved'
            )
          }
        >
          {saved ? (
            <div className="flex items-center gap-2">
              <span className="font-mono text-xs text-white/60">{saved}</span>
              <button
                className="btn btn-sm rounded-full"
                disabled={busy}
                onClick={() => void saveKey('')}
              >
                <Trash2 size={14} /> Remove
              </button>
            </div>
          ) : (
            <form
              className="flex items-center gap-2"
              onSubmit={(e) => {
                e.preventDefault();
                if (key.trim()) void saveKey(key);
              }}
            >
              <input
                type="password"
                autoComplete="off"
                className="input input-sm w-56 rounded-full font-mono text-xs"
                placeholder="Paste your key"
                value={key}
                onChange={(e) => setKey(e.target.value)}
              />
              <button
                className="btn btn-sm btn-primary rounded-full"
                disabled={busy || !key.trim()}
              >
                {busy ? <Loader2 size={14} className="animate-spin" /> : 'Save'}
              </button>
            </form>
          )}
        </Field>
        {saved && (
          <>
            <Field
              label="Show subtitles"
              hint="Also turned on and off with the button in the player"
            >
              <input
                type="checkbox"
                className="toggle toggle-primary"
                checked={on}
                onChange={(e) => void setOn(e.target.checked)}
              />
            </Field>
            <Field label="Language" hint="Speech in other languages is translated into this one">
              <select
                className="select select-sm w-56 rounded-full"
                value={language}
                onChange={(e) => void save({ liveSubtitleLanguage: e.target.value })}
              >
                {common.map((l) => (
                  <option key={'common-' + l.code} value={l.code}>
                    {l.name}
                  </option>
                ))}
                <hr />
                {languages.map((l) => (
                  <option key={l.code} value={l.code}>
                    {l.name}
                  </option>
                ))}
              </select>
            </Field>
          </>
        )}
      </div>
    </section>
  );
}
