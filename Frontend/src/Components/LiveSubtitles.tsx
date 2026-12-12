import { useEffect, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Captions, Check, ChevronLeft, ChevronRight } from 'lucide-react';
import { api, languageName, type SettingsPatch } from '../lib/api';
import { useCaptions } from '../lib/stores';
import { useBootstrap, useNav } from '../Context/AppContext';

export function useLiveSubtitles() {
  const qc = useQueryClient();
  const { data: boot } = useBootstrap();
  const settings = boot?.settings;
  const languages = (settings?.liveSubtitleLanguages ?? [])
    .map((code) => ({ code, name: languageName(code) ?? code }))
    .sort((a, b) => a.name.localeCompare(b.name));
  // English and the viewer's own language first, the same language that picks the commentary channel.
  const own = settings?.contentLanguage || settings?.contentLanguageAuto;
  const common = ['en', own]
    .filter((code, i, all) => code && all.indexOf(code) === i)
    .flatMap((code) => languages.filter((l) => l.code === code));
  // Until one is picked, subtitles come in the viewer's own language.
  const language = settings?.liveSubtitleLanguage || common[common.length - 1]?.code || 'en';
  const hasKey = !!settings?.sonioxKey;
  const on = hasKey && !!settings?.liveSubtitlesOn;
  const save = async (patch: SettingsPatch) => {
    qc.setQueryData(['bootstrap'], await api.updateSettings(patch));
  };
  const setOn = (value: boolean) =>
    save({ liveSubtitlesOn: value, liveSubtitleLanguage: language });
  // Picking a language means wanting to see it.
  const setLanguage = (code: string) => save({ liveSubtitleLanguage: code, liveSubtitlesOn: true });
  return { hasKey, on, setOn, language, setLanguage, languages, common };
}

/** Turns live subtitles on and off in the player; the language is picked in its settings menu. */
export function SubtitleToggle() {
  const { hasKey, on, setOn } = useLiveSubtitles();
  if (!hasKey) return null;
  return (
    <button
      onClick={(e) => {
        e.stopPropagation();
        void setOn(!on);
      }}
      className="relative flex h-10 w-10 items-center justify-center rounded-full text-white transition hover:bg-white/15"
    >
      <Captions size={22} className={on ? '' : 'opacity-70'} />
      <span
        className={`absolute bottom-1.5 h-0.5 rounded-full bg-primary transition-all ${on ? 'w-5' : 'w-0'}`}
      />
    </button>
  );
}

/** The row in the player's settings menu that opens the language list. */
export function SubtitleRow({ onOpen }: { onOpen: () => void }) {
  const { hasKey, language } = useLiveSubtitles();
  return (
    <button
      className="flex w-full items-center justify-between gap-4 rounded-lg px-3 py-2.5 text-sm hover:bg-white/5"
      onClick={onOpen}
    >
      Subtitles
      <span className="flex items-center gap-1 text-white/60">
        {hasKey ? (languageName(language) ?? language) : 'Off'}
        <ChevronRight size={16} />
      </span>
    </button>
  );
}

export function SubtitleList({ onBack, onDone }: { onBack: () => void; onDone: () => void }) {
  const nav = useNav();
  const { hasKey, on, language, setLanguage, languages, common } = useLiveSubtitles();
  const listRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    listRef.current?.querySelector('[data-selected]')?.scrollIntoView({ block: 'center' });
  }, []);

  const item = (code: string, name: string, key = code) => (
    <button
      key={key}
      data-selected={language === code ? '' : undefined}
      className={`flex w-full items-center justify-between gap-3 rounded-lg px-3 py-2 text-left text-sm hover:bg-white/5 ${
        language === code ? 'text-white' : 'text-white/75'
      }`}
      onClick={() => {
        if (code !== language || !on) void setLanguage(code);
        onDone();
      }}
    >
      {name}
      {language === code && <Check size={16} className="shrink-0 text-primary" />}
    </button>
  );

  return (
    <div className="flex flex-col">
      <button
        className="flex items-center gap-2 rounded-lg px-2 py-2.5 text-sm font-medium hover:bg-white/5"
        onClick={onBack}
      >
        <ChevronLeft size={18} /> Subtitles
      </button>
      <div className="my-1 h-px bg-white/10" />
      {hasKey ? (
        <div ref={listRef} className="max-h-72 overflow-y-auto">
          {common.map((l) => item(l.code, l.name, 'common-' + l.code))}
          <div className="mx-3 my-1 h-px bg-white/10" />
          {languages.map((l) => item(l.code, l.name))}
        </div>
      ) : (
        <div className="flex flex-col gap-3 px-3 py-2 text-sm text-white/70">
          Live subtitles are transcribed and translated by Soniox. Add your API key in Settings to
          turn them on.
          <button
            className="btn btn-sm btn-primary w-fit rounded-full"
            onClick={() => nav.go({ name: 'settings' })}
          >
            Open Settings
          </button>
        </div>
      )}
    </div>
  );
}

let measurer: CanvasRenderingContext2D | null = null;

function measure(text: string, font: string) {
  measurer ??= document.createElement('canvas').getContext('2d');
  if (!measurer) return text.length * 10;
  measurer.font = font;
  return measurer.measureText(text).width;
}

/**
 * Wraps the running caption from the top line's start and keeps the last two lines. The top line only changes
 * when a third line starts, so lines move up whole instead of losing words from the front.
 */
function wrap(text: string, base: number, start: number | null, width: number, font: string) {
  if (!text) return { start: null, lines: [] as string[] };
  let from = start === null || start < base ? 0 : start - base;
  if (from > 0 && text[from - 1] !== ' ' && text[from] !== ' ') {
    const next = text.indexOf(' ', from);
    from = next >= 0 ? next : Math.max(0, text.lastIndexOf(' '));
  }
  const lines: { at: number; text: string }[] = [];
  for (const m of text.slice(from).matchAll(/\S+/g)) {
    const at = from + m.index;
    const last = lines[lines.length - 1];
    if (last && measure(last.text + ' ' + m[0], font) <= width) last.text += ' ' + m[0];
    else lines.push({ at, text: m[0] });
  }
  const shown = lines.slice(-2);
  return { start: shown.length ? base + shown[0].at : start, lines: shown.map((l) => l.text) };
}

/** Live subtitles over the picture; `lift` keeps them clear of the player controls. */
export function CaptionOverlay({
  width,
  height,
  lift,
}: {
  width: number;
  height: number;
  lift: number;
}) {
  const { text, base, error } = useCaptions();
  const { on } = useLiveSubtitles();
  const size = Math.round(Math.min(40, Math.max(13, height * 0.036)));
  const font = `500 ${size}px ${getComputedStyle(document.body).fontFamily}`;
  const lineWidth = Math.min(1024, width * 0.84) - size * 0.8 - 4;
  const key = `${base}|${lineWidth}|${font}|${text}`;
  const [layout, setLayout] = useState({
    key: '',
    start: null as number | null,
    lines: [] as string[],
  });
  let current = layout;
  if (layout.key !== key) {
    current = { key, ...wrap(text, base ?? 0, layout.start, lineWidth, font) };
    setLayout(current);
  }

  if (!on || (!text && !error)) return null;
  return (
    <div
      className="pointer-events-none absolute inset-x-0 flex justify-center px-[8%] transition-[bottom] duration-300"
      style={{ bottom: lift > 0 ? lift + 24 : height * 0.06 }}
    >
      {text ? (
        <div
          className="flex flex-col items-center font-medium text-white"
          style={{ fontSize: size, lineHeight: 1.4 }}
        >
          {current.lines.map((line, i) => (
            <span
              key={i}
              className="whitespace-nowrap rounded-md bg-black/75 px-[0.4em] py-[0.05em]"
            >
              {line}
            </span>
          ))}
        </div>
      ) : (
        <p className="rounded-full bg-black/70 px-4 py-1.5 text-sm text-white/70">{error}</p>
      )}
    </div>
  );
}
