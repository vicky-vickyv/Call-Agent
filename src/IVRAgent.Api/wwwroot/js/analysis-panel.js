/* The call details drawer's player, conversation, AI analysis tab and report (dashboard.js calls loadAnalysis(sid, call) after it has filled the drawer).
   - The player under the header plays the recording. It shows a waveform with the moments that matter as dots. Until the recording is played, the waveform
     is estimated from the transcript. Once played, it is drawn from the recording itself, coloured by speaker (the WAV is stereo: caller left, agent right).
   - A one-line summary sits under the player, with "More" for the rest.
   - The Conversation tab shows the transcript as chat bubbles. Key presses and lookups appear as small chips, and the lines the review found something on
     are marked. Each bubble plays the recording from its line.
   - The AI analysis tab opens on one result (Done / Follow up / Ended early / No conversation / Problem, dashboard.js callResult) with a fixed-words headline, the summary and what is to do. Then: what the caller came for, the
     caller's mood, the checks, the details taken and, folded away, the numbers for developers.
   - callReport() downloads the call as one printable page; callData() downloads its data as a JSON file.
   A call that has not been analysed shows an "Analyse" button (POST /api/analysis/{sid}/run), then follows the progress (GET /api/analysis/{sid}/status). */
(function () {
  'use strict';
  const API = '/api/analysis/';
  const BARS = 140;
  let token = 0;
  let view = null;   // the call on screen: { call, marks, checks, a (the analysis), v (the verdict) }
  const P = { audio: null, ready: false, dur: 0, cur: 0, line: 0, pline: -1, bars: [], token: 0 };

  const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  // a key press on the keypad (the caller's line carries a note such as "menu: book a demo" or "typed on the keypad")
  const isKey = t => t.who === 'caller' && /menu:|keypad|pressed/i.test(t.note || '');
  const num = v => (v == null || v === '' || isNaN(v)) ? null : Number(v);
  const nice = v => { const s = String(v ?? '').replaceAll('_', ' ').trim(); return s ? s[0].toUpperCase() + s.slice(1) : ''; };
  const yes = v => v === true || v === 1 || v === '1' || v === 'true';
  const mmss = s => { s = Math.max(0, Math.floor(s || 0)); return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`; };
  const svg = (id, cls) => `<svg class="i${cls ? ' ' + cls : ''}" aria-hidden="true"><use href="#i-${id}"/></svg>`;
  const byId = id => document.getElementById(id);

  // The recording of the WHOLE call (Twilio's, with the part passed to a person) starts when the call was answered, a little before the audio stream whose times the transcript counts from:
  // a moment at T s of the transcript is at T + offOf(call) s of that recording. Every time the drawer shows is on the recording's clock, so what is read matches what is heard.
  const wholeOf = call => call?.recordingKind === 'whole';
  const offOf = call => (wholeOf(call) && call.recordingOffsetMs != null ? Number(call.recordingOffsetMs) / 1000 : 0);
  const segsOf = call => (wholeOf(call) ? call.segments || [] : []);
  const off = () => offOf(view?.call);
  const BAND = { ringing: 'Ringing', person: 'Team member' };
  const OUTCOME = { completed: 'answered', 'no-answer': 'nobody answered', busy: 'the line was busy', failed: 'could not be connected', canceled: 'cancelled' };
  const VERDICT = { done: 'Done', follow: 'Follow up', early: 'Ended early', quiet: 'No conversation', problem: 'Problem' };
  const CHECK = { pass: ['check-c', 'an-pass'], warn: ['alert', 'an-warn'], fail: ['x-c', 'an-fail'] };
  const KINDS = [['key', 'Key pressed'], ['tool', 'Lookup / saved'], ['good', 'Went well'], ['warn', 'Check this'], ['fail', 'Went wrong']];

  // An issue's text as the issue table keeps it ("live: X | second: Y | why: Z") back into its parts
  function parts(text) {
    const o = {};
    String(text || '').split(' | ').forEach(p => {
      const m = /^(\w+):\s*([\s\S]*)$/.exec(p);
      if (m) o[m[1]] = m[2]; else o.text = (o.text ? o.text + ' | ' : '') + p;
    });
    return o;
  }

  function style() {
    if (byId('analysisStyle')) return;
    const s = document.createElement('style');
    s.id = 'analysisStyle';
    s.textContent = `
      .an{display:grid;gap:14px}
      .an-verdict{border-radius:14px;padding:14px 16px;display:grid;grid-template-columns:auto 1fr;gap:6px 12px;align-items:center}
      .an-verdict.done{background:var(--teal-soft)}.an-verdict.follow{background:var(--brand-soft)}.an-verdict.problem{background:var(--rose-soft)}.an-verdict.quiet,.an-verdict.early{background:var(--surface-2)}
      .an-badge{font-size:11.5px;font-weight:700;letter-spacing:.08em;text-transform:uppercase;padding:3px 9px;border-radius:999px;color:var(--surface);white-space:nowrap}
      .done .an-badge{background:var(--teal)}.follow .an-badge{background:var(--brand)}.problem .an-badge{background:var(--rose)}.quiet .an-badge,.early .an-badge{background:var(--ink-2)}
      .an-todo{grid-column:1/-1;background:var(--surface);border:1px solid var(--line);border-radius:10px;padding:9px 12px;font-size:var(--fs-sub,14px);color:var(--ink)}
      .an-strip{display:grid;grid-template-columns:repeat(auto-fit,minmax(130px,1fr));gap:10px}
      .an-strip div{background:var(--surface-2);border:1px solid var(--line);border-radius:10px;padding:8px 12px}
      .an-strip small{display:block;color:var(--muted);font-size:12px}.an-strip b{font-weight:600;color:var(--ink)}
      .an-q{display:flex;align-items:center;gap:12px;margin:0 0 8px;font-size:var(--fs-sub,14px);color:var(--muted)}
      .an-q .bar{flex:1;height:8px;border-radius:8px;background:var(--gray-soft);overflow:hidden}.an-q .bar i{display:block;height:100%;background:var(--brand)}.an-q b{color:var(--ink)}
      .an-verdict h3{margin:0;font-size:16.5px;line-height:1.35;color:var(--ink)}
      .an-verdict p{grid-column:1/-1;margin:0;color:var(--ink-2);font-size:var(--fs-sub,14px);line-height:1.5}
      .an-acts{grid-column:1/-1;display:flex;gap:8px;flex-wrap:wrap;margin-top:4px}
      .an-btn{display:inline-flex;align-items:center;gap:6px;border:1px solid var(--line-2);background:var(--surface);color:var(--ink);border-radius:999px;padding:6px 12px;font:inherit;font-size:13.5px;cursor:pointer}
      .an-btn:hover{border-color:var(--brand);color:var(--brand)}
      .an-btn.primary{background:var(--brand);border-color:var(--brand);color:#fff}
      .an-btn.primary:hover{opacity:.9;color:#fff}
      .an-btn .i{width:13px;height:13px}
      .an-sec{border:1px solid var(--line);border-radius:14px;padding:12px 14px}
      .an-sec h4{margin:0 0 10px;font-size:var(--fs-th,12.5px);letter-spacing:.06em;text-transform:uppercase;color:var(--muted);font-weight:700;display:flex;justify-content:space-between;gap:8px}
      .an-sec h4 span+span{text-transform:none;letter-spacing:0;font-weight:600}
      .an-goal{display:flex;justify-content:space-between;align-items:center;gap:10px;flex-wrap:wrap}
      .an-goal b{font-size:15.5px;color:var(--ink)}
      .an-goal p{width:100%;margin:2px 0 0;color:var(--ink-2);font-size:var(--fs-sub,14px)}
      .an-next{margin-top:10px;background:var(--surface-2);border-radius:10px;padding:9px 12px;font-size:var(--fs-sub,14px);color:var(--ink)}
      .an-link{background:none;border:0;color:var(--brand);cursor:pointer;font:inherit;font-size:12.5px;padding:2px 4px;white-space:nowrap}
      .an-link:hover{text-decoration:underline}
      .an-mood{display:flex;align-items:center;gap:8px;flex-wrap:wrap}
      .an-mood p{width:100%;margin:4px 0 0;font-size:var(--fs-sub,14px);color:var(--ink-2)}
      .an-face{font-weight:600;padding:3px 10px;border-radius:999px;font-size:12.5px}
      .an-face.calm,.an-face.warn{background:var(--gray-soft);color:var(--ink-2)}.an-face.good{background:var(--teal-soft);color:var(--teal)}.an-face.bad{background:var(--rose-soft);color:var(--rose)}
      .an-checks{list-style:none;margin:0;padding:0}
      .an-checks li{display:grid;grid-template-columns:20px 1fr auto;gap:10px;align-items:start;padding:7px 0;border-top:1px solid var(--line);font-size:var(--fs-sub,14px);color:var(--ink)}
      .an-checks li:first-child{border-top:0}
      .an-checks .i{width:17px;height:17px;margin-top:1px}
      .an-checks small{display:block;color:var(--muted);font-size:12.5px;margin-top:1px}
      .an-pass{color:var(--teal)}.an-warn{color:var(--muted)}.an-fail{color:var(--rose)}
      .an-details{display:grid;grid-template-columns:repeat(auto-fit,minmax(140px,1fr));gap:10px 16px}
      .an-details span{display:block;font-size:12.5px;color:var(--muted)}
      .an-details b{font-weight:600;color:var(--ink);word-break:break-word}
      .an-details .flag b{color:var(--amber)}
      .an-dev{border:1px dashed var(--line-2);border-radius:14px;padding:10px 14px}
      .an-dev summary{cursor:pointer;color:var(--muted);font-size:13.5px}
      .an-devgrid{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:8px 16px;margin-top:10px;font-size:13.5px;color:var(--ink)}
      .an-devgrid span{display:block;color:var(--muted);font-size:12px}
      .an-devnote{margin-top:10px;font-size:12.5px;color:var(--muted);line-height:1.5}
      .an-mini{display:flex;align-items:center;gap:10px;flex-wrap:wrap;border-radius:12px;padding:10px 12px;cursor:pointer;border:0;width:100%;text-align:left;font:inherit;color:var(--ink)}
      .an-mini.done{background:var(--teal-soft)}.an-mini.follow{background:var(--brand-soft)}.an-mini.problem{background:var(--rose-soft)}.an-mini.quiet,.an-mini.early{background:var(--surface-2)}
      .an-mini b{font-weight:600}
      .an-run{display:flex;align-items:center;gap:10px;flex-wrap:wrap}
      .an-msg{font-size:var(--fs-sub,14px);color:var(--muted)}
      .an-err{color:var(--rose,var(--red,#CF4A5E))}

      #callPlayer{flex:none;padding:10px 24px 8px;border-bottom:1px solid var(--line);background:var(--surface)}
      #callPlayer:empty{display:none}
      .cp-row{display:flex;align-items:center;gap:12px}
      .cp-btn{width:36px;height:36px;border-radius:50%;border:0;background:var(--brand);color:#fff;display:grid;place-items:center;cursor:pointer;flex:none}
      .cp-btn:disabled{background:var(--surface-3);color:var(--muted);cursor:not-allowed}
      .cp-btn .i{width:14px;height:14px}
      .cp-btn.busy{position:relative;cursor:progress}
      .cp-btn.busy .i{opacity:0}
      .cp-btn.busy::after{content:"";position:absolute;inset:0;margin:auto;width:18px;height:18px;border-radius:50%;border:2px solid rgba(255,255,255,.35);border-top-color:#fff;animation:cp-spin .7s linear infinite}
      @keyframes cp-spin{to{transform:rotate(360deg)}}
      @media (prefers-reduced-motion:reduce){.cp-btn.busy::after{animation-duration:2s}}
      .cp-wave{position:relative;flex:1;min-width:0;height:44px;cursor:pointer}
      .cp-bars{position:absolute;inset:0;display:flex;align-items:center;gap:1px}
      .cp-bars i{flex:1;min-width:1px;border-radius:2px;background:var(--gray);opacity:.45;min-height:2px}
      .cp-bars i.n{background:var(--brand)}
      .cp-bars i.done{opacity:1}
      .cp-head{position:absolute;top:0;bottom:0;width:2px;background:var(--ink);opacity:.75;pointer-events:none;left:0}
      .cp-dot{position:absolute;top:-6px;transform:translateX(-50%);width:11px;height:11px;border-radius:50%;border:2px solid var(--surface);box-shadow:0 0 0 1px var(--line-2);padding:0;cursor:pointer}
      .cp-dot:hover{transform:translateX(-50%) scale(1.35)}
      .cp-dot.key,.cp-k.key i{background:var(--gray)}.cp-dot.tool,.cp-k.tool i{background:var(--sky,var(--brand))}.cp-dot.good,.cp-k.good i{background:var(--teal)}.cp-dot.warn,.cp-k.warn i{background:var(--amber)}.cp-dot.fail,.cp-k.fail i{background:var(--rose)}
      .cp-time{font-size:12.5px;color:var(--muted);font-variant-numeric:tabular-nums;white-space:nowrap}
      .cp-dl{color:var(--muted);display:grid;place-items:center;padding:4px;border-radius:8px}
      .cp-dl:hover{color:var(--brand);background:var(--surface-2)}
      .cp-key{display:flex;gap:12px;flex-wrap:wrap;font-size:11.5px;color:var(--muted);margin:6px 0 0 48px}
      .cp-k{display:inline-flex;align-items:center;gap:5px}
      .cp-k i{width:8px;height:8px;border-radius:50%;display:inline-block}
      .cp-k.nova i{border-radius:2px;background:var(--brand)}.cp-k.caller i{border-radius:2px;background:var(--gray)}
      .cp-note{color:var(--muted);font-style:italic}
      #callQuick{flex:none;padding:10px 24px;border-bottom:1px solid var(--line);font-size:var(--fs-body,14.5px);color:var(--ink);line-height:1.45}
      #callQuick .i{width:15px;height:15px;color:var(--brand);vertical-align:-2px;margin-right:4px}
      .cq-more{background:none;border:0;color:var(--brand);cursor:pointer;font:inherit;font-size:13.5px;padding:0 0 0 6px}
      .cq-full{color:var(--ink-2);font-size:13.5px;margin-top:4px}

      .cv{display:grid;gap:8px}
      .cv-msg{display:flex;gap:8px;align-items:flex-end;max-width:88%;border-radius:16px;transition:background .3s}
      .cv-msg.caller{justify-self:start}
      .cv-msg.nova{justify-self:end;flex-direction:row-reverse}
      .cv-bub{border-radius:14px;padding:8px 12px;font-size:var(--fs-body,14.5px);line-height:1.45;border:1px solid transparent;color:var(--ink);min-width:0;word-break:break-word}
      .caller .cv-bub{background:var(--surface-3);border-bottom-left-radius:4px}
      .nova .cv-bub{background:var(--brand-soft);border-bottom-right-radius:4px}
      .cv-bub small{display:block;font-size:11.5px;color:var(--muted);margin-bottom:2px}
      .cv-msg.warn .cv-bub{border-color:var(--amber);box-shadow:inset 3px 0 0 var(--amber)}
      .cv-msg.fail .cv-bub{border-color:var(--rose);box-shadow:inset 3px 0 0 var(--rose)}
      .cv-flag{display:block;margin-top:5px;font-size:12.5px;font-weight:600}
      .cv-msg.good .cv-bub{border-color:var(--teal)}
      .cv-flag.warn{color:var(--amber)}.cv-flag.fail{color:var(--rose)}.cv-flag.good{color:var(--teal)}
      .an-insights{display:grid;grid-template-columns:repeat(auto-fit,minmax(160px,1fr));gap:10px}
      .an-ins{border-radius:12px;padding:10px 12px}
      .an-ins h5{margin:0 0 6px;font-size:13.5px;display:flex;align-items:center;gap:6px}
      .an-ins h5 .i{width:15px;height:15px}
      .an-ins ul{margin:0;padding:0;list-style:none;display:grid;gap:6px}
      .an-ins li{font-size:13.5px;color:var(--ink);line-height:1.4}
      .an-ins li small{display:block;color:var(--ink-2);font-size:12.5px;margin-top:2px}
      .an-ins.interest{background:var(--teal-soft)}.an-ins.interest h5{color:var(--teal)}
      .an-ins.risk{background:var(--rose-soft)}.an-ins.risk h5{color:var(--rose)}
      .an-ins.missed{background:var(--amber-soft)}.an-ins.missed h5{color:var(--amber)}
      .an-nextstep{display:grid;grid-template-columns:auto 1fr auto;gap:12px;align-items:center}
      .an-nextstep b{font-weight:600;color:var(--ink)}
      .an-nextstep small{display:block;color:var(--muted);font-size:12.5px}
      .an-fix{display:grid;gap:8px}
      .an-fix>div{display:grid;grid-template-columns:72px 1fr;gap:10px;font-size:var(--fs-sub,14px);color:var(--ink)}
      .an-fix>div>span{color:var(--muted);font-size:12.5px;padding-top:1px}
      .an-where{display:inline-block;font-size:12px;font-weight:600;background:var(--surface-3);border-radius:6px;padding:1px 8px;margin-left:6px;color:var(--ink-2)}
      .cv-alt{display:block;font-size:12.5px;color:var(--amber);margin-top:2px}
      .cv-msg.playing .cv-bub{outline:2px solid var(--brand);outline-offset:2px}
      .cv-msg.flash .cv-bub,.cv-sys.flash{animation:cvflash 1.6s ease}
      @keyframes cvflash{0%,40%{box-shadow:0 0 0 4px var(--brand-soft)}100%{box-shadow:none}}
      .cv-play{border:1px solid var(--line-2);background:var(--surface);border-radius:50%;width:26px;height:26px;display:grid;place-items:center;cursor:pointer;flex:none;color:var(--muted);padding:0}
      .cv-play:hover{color:var(--brand);border-color:var(--brand)}
      .cv-play .i{width:10px;height:10px}
      .cv-sys{justify-self:center;font-size:12px;color:var(--muted);background:var(--surface-2);border:1px solid var(--line);border-radius:999px;padding:2px 10px;display:inline-flex;gap:6px;align-items:center;max-width:92%;text-align:center}
      .cv-sys i{width:7px;height:7px;border-radius:50%;display:inline-block;flex:none}
      .cv-sys.key i{background:var(--gray)}.cv-sys.tool i{background:var(--sky,var(--brand))}
      .cv-sys.warn{border-color:var(--amber);color:var(--amber)}.cv-sys.fail{border-color:var(--rose);color:var(--rose)}
      .an-tlist{list-style:none;margin:0;padding:0;display:grid;gap:6px}
      .an-tlist li{font-size:var(--fs-sub,14px);color:var(--ink);line-height:1.45}
      .an-tlist small{color:var(--muted);font-size:12.5px}
      .cp-bars i.p{background:var(--teal)}
      .cp-wave.has-bands{height:54px}.cp-wave.has-bands .cp-bars{bottom:10px}
      .cp-bands{position:absolute;left:0;right:0;bottom:0;height:5px}
      .cp-bands i{position:absolute;top:0;bottom:0;border-radius:3px}
      .cp-bands i.assistant{background:var(--brand)}.cp-bands i.person{background:var(--teal)}.cp-bands i.ringing{background:var(--c5)}
      .cp-k.person i{border-radius:2px;background:var(--teal)}.cp-k.ring i{border-radius:2px;background:var(--c5)}
      .cv-msg.team{justify-self:end;flex-direction:row-reverse}
      .team .cv-bub{background:var(--teal-soft);border-bottom-right-radius:4px}
      .cv-msg.playing.team .cv-bub{outline-color:var(--teal)}
      .cv-sys.transfer{border-color:var(--teal);color:var(--teal);background:var(--teal-soft);font-weight:600}
      .cv-sys.transfer i{background:var(--teal)}`;
    document.head.appendChild(s);
  }

  /* ---------------- what the review found ---------------- */

  // A call in which the caller never said a word: to the assistant (only key presses, if any) and, when a team member answered, not to them either. There is no conversation to call good or bad:
  // the verdict, the "got what they came for" row and the "finished properly" row would all be guesses.
  function quietOf(a, call) {
    if ((call?.transcript || []).some(t => t.who === 'caller' && !isKey(t) && String(t.text || '').trim())) return false;
    const t = a?.review?.team_review;
    if (t && typeof t === 'object') return t.handled === false || !t.caller_mood?.sentiment || t.caller_mood.sentiment === 'unknown';
    return !call?.transfer;   // a call passed to a person that has no review of that part (older reviews): the caller may have talked to them
  }

  // The checks, each passed / to look at / failed, from what the review found. Only what the review can say is listed.
  function checksOf(a, call) {
    const r = a.review || {}, issues = a.issues || [], row = a.call || {};
    const quiet = quietOf(a, call);
    const of = k => issues.filter(i => i.Kind === k);
    const out = [];
    const res = r.resolution || {};
    if (res.state && res.state !== 'unknown' && !quiet)
      out.push({
        s: res.state === 'resolved' ? 'pass' : res.state === 'partly' ? 'warn' : 'fail', res: true, ev: res.reason, why: res.reason, line: (res.evidence || [])[0],
        t: res.state === 'resolved' ? 'The caller got what they came for' : res.state === 'partly' ? 'The caller got only part of what they came for' : 'The caller did not get what they came for'
      });

    const mistakes = of('assistant_issue');
    if (mistakes.length) mistakes.forEach(i => out.push({ s: i.Severity === 'low' ? 'warn' : 'fail', t: i.Text, ev: nice(i.Type) + (i.Severity ? ' · ' + i.Severity : ''), line: i.Line }));
    else out.push({ s: 'pass', t: 'No mistakes found in what the assistant said' });

    const conflicts = of('fact_conflict');
    if (conflicts.length) conflicts.forEach(i => {
      const p = parts(i.Text);
      out.push({ s: 'warn', t: p.said && p.saved ? `Saved “${p.saved}”, the caller said “${p.said}”` : (p.text || i.Text), ev: p.why, why: p.why, line: i.Line, value: p.saved });
    });
    else if (yes(row.RequestSaved)) out.push({ s: 'pass', t: 'Saved details match what the caller said' });

    const heard = of('recognition_flag');
    if (heard.length) heard.forEach(i => {
      const p = parts(i.Text);
      out.push({
        s: 'warn', line: i.Line, value: p.live, second: p.second,
        t: p.live && p.second ? `Heard two ways: “${p.live}” or “${p.second}”` : (p.text || i.Text),
        ev: 'The two transcripts differ: listen to the line',
        why: p.live && p.second ? `Live heard “${p.live}”, the second transcript heard “${p.second}”. A read-back uses the live words, so a yes from the caller does not settle it: listen to the line.` : p.why
      });
    });
    else if (a.secondTranscript) out.push({ s: 'pass', t: 'Both transcripts heard the caller the same way' });

    const unanswered = of('unanswered_question');
    if (unanswered.length) unanswered.forEach(i => out.push({ s: 'warn', t: `Not answered: “${i.Text}”`, line: i.Line }));
    else if ((r.caller_questions || []).length) out.push({ s: 'pass', t: 'Answered the caller’s questions' });

    of('risk').forEach(i => out.push({ s: i.Severity === 'high' ? 'fail' : 'warn', t: i.Text, ev: nice(i.Type), line: i.Line }));
    of('sensitive_data').forEach(i => out.push({ s: 'warn', t: `${nice(i.Type)} said aloud by the ${i.Text || 'caller'}`, line: i.Line }));

    const hungUp = r.caller_experience?.hung_up_before_finishing;
    if (quiet) out.push({ s: 'warn', t: 'The caller said nothing, so the call could not do what it was for' });
    else out.push(hungUp ? { s: 'fail', t: 'The caller hung up before the call was finished', hang: true } : { s: 'pass', t: 'The call was finished properly' });
    return out;
  }

  // The result of the call (the same words and rule as the list: dashboard.js callResult), its headline, the summary and, for a Follow up, what is to do. The checks are NOT part of it: a mistake
  // stays in the Checks list and never changes the result or the headline.
  function verdictOf(a, call) {
    const r = a.review || {}, row = a.call && (a.call.Outcome || a.call.Resolution || a.call.Summary) ? a.call : {
      Outcome: r.outcome?.value, Resolution: r.resolution?.state, Sentiment: r.caller_experience?.sentiment, NeedsHuman: r.needs_human?.value, Intent: r.intent?.value, Summary: r.summary };
    const res = window.callResult ? window.callResult(row, call?.status, { quiet: quietOf(a, call) }) : null;
    const level = res?.level || 'early';
    return { level, head: res?.head || 'Not clear', note: res?.note || '', why: r.summary || (level === 'quiet' ? 'The caller only pressed a key, or nothing, so there was no conversation to judge.' : ''), todo: level === 'follow' ? todoOf(r) : '' };
  }

  // what somebody has to do on a Follow up: the next step, else the first follow-up or promise, else why a person is needed
  function todoOf(r) {
    // a promise counts only when a person made it (the assistant's own "I can offer ..." is not a task), and why a person is needed comes before it
    const n = r.next_step, fu = (r.follow_ups || []).find(f => f.action), promise = (r.commitments || []).find(x => x.what && x.by && x.by !== 'caller' && x.by !== 'assistant');
    // a manager is asked to read the team member's part: that reason is the task (the call's own reason can say the opposite, e.g. "no problem found")
    const look = r.team_review?.needs_look?.value && r.team_review.needs_look.reason;
    const what = n?.what || fu?.action || look || (yes(r.needs_human?.value) ? r.needs_human.reason : '') || (promise ? promise.what + (promise.when ? ` (${promise.when})` : '') : '');
    if (!what) return '';
    const who = n?.what ? [team(n.owner), n.when].filter(Boolean).join(' · ') : fu ? team(fu.owner) : '';
    return who ? `${what} (${who})` : what;
  }

  // the facts at a glance under the result: how it went, the caller's mood, how hard they had to work, and whether a next step was agreed
  function stripHtml(r) {
    const RES = { resolved: 'Done', partly: 'Partly done', not_resolved: 'Not done' }, EFF = { low: 'Low', medium: 'Some', high: 'High' }, NEXT = { firm: 'Agreed', vague: 'Not clear', none: 'None' };
    const cell = (k, v) => `<div><small>${k}</small><b>${v}</b></div>`;
    return `<div class="an-strip">${cell('Result', esc(RES[r.resolution?.state] || '—'))}${cell('Caller mood', window.moodDot ? window.moodDot(r.caller_experience?.sentiment) : '—')}
      ${cell('Caller effort', esc(EFF[r.caller_effort?.level] || '—'))}${cell('Next step', esc(NEXT[r.next_step?.firmness] || '—'))}</div>`;
  }

  // The moments on the player: keys pressed, lookups and saves, what went well, what to check and what went wrong
  // person: the team member's part (its lines are numbered after the transcript's, so a finding can be on one of them)
  function marksOf(call, checks, r, person = []) {
    const lines = call?.transcript || [];
    const at = n => lines[n - 1] ? lines[n - 1].atMs / 1000 : person[n - lines.length - 1] ? person[n - lines.length - 1].startMs / 1000 : null;
    const marks = [];
    lines.forEach((t, i) => { if (isKey(t)) marks.push({ t: t.atMs / 1000, kind: 'key', label: nice(t.note), line: i + 1 }); });
    toolsOf(call).forEach(tool => marks.push({ t: tool.atMs / 1000, kind: 'tool', label: toolLabel(tool), line: lineAfter(lines, tool.atMs) }));
    (r?.call_moments || []).filter(m => m.type === 'positive' && at(m.line) != null).slice(0, 4)
      .forEach(m => marks.push({ t: at(m.line), kind: 'good', label: m.title, line: m.line }));
    (checks || []).filter(k => k.s !== 'pass' && at(k.line) != null).forEach(k => marks.push({ t: at(k.line), kind: k.s, label: k.t, line: k.line }));
    notesOf(r).filter(x => at(x.line) != null && !marks.some(m => m.line === x.line && m.kind === x.s))
      .forEach(x => marks.push({ t: at(x.line), kind: x.s, label: x.t, line: x.line }));
    return marks;
  }

  // what the newer reviews add on a line: a missed chance (to check) and the caller's interest (went well)
  // what the assistant should have done, without a leading "should have" (the reviewer writes it either way)
  const better = m => String(m?.should_have || '').replace(/^\s*(it\s+)?should\s+have\s+/i, '').trim();
  const notesOf = r => (r?.missed_opportunities || []).map(m => ({ s: 'warn', t: better(m) ? 'Better: ' + better(m) : 'Missed: ' + m.what, line: m.line }))
    .concat((r?.buying_signals || []).map(b => ({ s: 'good', t: 'Interest: ' + b.signal, line: b.line })))
    .concat((r?.team_review?.issues || []).map(i => ({ s: i.severity === 'high' ? 'fail' : 'warn', t: 'Team member: ' + i.what, line: i.line })));   // a problem on a line of the team member's part

  // the lookups and what was saved or passed on; a single detail being noted (save_info), a step the system refused and the hang-up are left out
  const toolsOf = call => (call?.tools || []).filter(tool => !/^(save_info|end_call)$/.test(tool.name) && !/refused|unchanged/.test(tool.log || ''));
  const toolLabel = tool => { const log = String(tool.log || tool.name || '').replace(/\s+/g, ' '); return log.length > 90 ? log.slice(0, 88) + '…' : log; };
  const lineAfter = (lines, ms) => { const i = lines.findIndex(l => l.atMs >= ms); return i < 0 ? lines.length : i + 1; };

  /* ---------------- the player ---------------- */

  const durationOf = call => {
    if (wholeOf(call) && num(call.recordingSeconds)) return Number(call.recordingSeconds);
    const lines = call?.transcript || [];
    const last = lines.length ? lines[lines.length - 1].atMs / 1000 + 3 : 0;
    return Math.max(last, Math.min(num(call?.durationSeconds) || 0, last ? last + 20 : Infinity)) || 1;
  };

  // until the recording is played: bars where someone speaks, estimated from the transcript, in the speaker's colour ('n' the assistant, 'p' the team member, '' the caller)
  function estimatedBars(call, dur) {
    const o = offOf(call);
    const lines = (call?.transcript || []).filter(t => !isKey(t) && (t.who === 'agent' || t.who === 'caller'));
    const words = t => String(t.text || '').split(/\s+/).filter(Boolean).length;
    const spans = lines.map((t, i) => {
      const at = t.atMs / 1000 + o, next = lines[i + 1] ? lines[i + 1].atMs / 1000 + o : dur, prev = i ? lines[i - 1].atMs / 1000 + o : 0;
      return t.who === 'agent' ? [at, Math.min(next, at + Math.max(1, words(t) * 0.4)), 'n'] : [Math.max(prev, at - Math.max(0.8, words(t) * 0.38)), at, ''];
    }).concat((view?.person || []).map(p => [p.startMs / 1000 + o, p.endMs / 1000 + o, p.who === 'person' ? 'p' : '']));   // the team member's part, once it has been written down
    return Array.from({ length: BARS }, (_, b) => {
      const t = (b + 0.5) / BARS * dur;
      const s = spans.find(([a, z]) => t >= a && t <= z);
      return s ? [28 + Math.abs(Math.sin(b * 1.7)) * 46 + Math.abs(Math.cos(b * 0.6)) * 22, s[2]] : [5, ''];
    });
  }

  function barsHtml() { return P.bars.map(([h, k]) => `<i class="${k || ''}" style="height:${Math.min(100, Math.max(4, h)).toFixed(0)}%"></i>`).join(''); }

  // the stretches of a recording of the whole call under the waveform: the assistant, the ringing, the team member
  function bandsHtml() {
    const s = segsOf(view?.call);
    if (!s.some(x => x.who !== 'assistant') || !(P.dur > 0)) return '';
    const name = view?.call?.persona || 'Assistant';
    return `<div class="cp-bands" id="cpBands">${s.map(x => {
      const from = x.fromMs / 1000, to = x.toMs / 1000;
      return `<i class="${esc(x.who)}" style="left:${Math.min(100, from / P.dur * 100).toFixed(2)}%;width:${Math.max(0.4, (to - from) / P.dur * 100).toFixed(2)}%" title="${esc(x.who === 'assistant' ? name : BAND[x.who] || x.who)} · ${mmss(from)}–${mmss(to)}"></i>`;
    }).join('')}</div>`;
  }

  function dotsHtml() {
    const o = off();
    return (view?.marks || []).map(m => `<button type="button" class="cp-dot ${m.kind}" style="left:${Math.min(100, (m.t + o) / P.dur * 100).toFixed(2)}%" data-cp-mark="${m.line}" data-cp-at="${m.t}" title="${esc(m.label)} · ${mmss(m.t + o)}" aria-label="${esc(m.label)} at ${mmss(m.t + o)}"></button>`).join('');
  }

  function keyHtml() {
    const kinds = KINDS.filter(k => (view?.marks || []).some(m => m.kind === k[0]));
    const s = segsOf(view?.call);
    return `<span class="cp-k nova"><i></i>${esc(view?.call?.persona || 'Assistant')}</span><span class="cp-k caller"><i></i>Caller</span>`
      + (s.some(x => x.who === 'person') ? '<span class="cp-k person"><i></i>Team member</span>' : '')
      + (s.some(x => x.who === 'ringing') ? '<span class="cp-k ring"><i></i>Ringing</span>' : '')
      + kinds.map(k => `<span class="cp-k ${k[0]}"><i></i>${k[1]}</span>`).join('')
      + (!view?.call?.recordingUrl ? '' : '<span class="cp-note">waveform estimated from the conversation</span>');
  }

  function renderPlayer() {
    const box = byId('callPlayer');
    if (!box || !view) return;
    const call = view.call;
    if (!(call?.transcript || []).length && !call?.recordingUrl) { box.innerHTML = ''; return; }
    const can = !!call?.recordingUrl;
    box.innerHTML = `<div class="cp-row">
        <button type="button" class="cp-btn" id="cpBtn" data-cp-toggle ${can ? 'aria-label="Play the recording"' : 'disabled aria-label="No recording" title="There is no recording of this call"'}>${svg('play')}</button>
        <div class="cp-wave${bandsHtml() ? ' has-bands' : ''}" id="cpWave" data-cp-wave ${can ? 'tabindex="0" role="slider" aria-label="Position in the recording: arrow keys move 5 seconds, space plays or pauses" aria-valuemin="0"' : ''}><div class="cp-bars" id="cpBars">${barsHtml()}</div>${bandsHtml()}<span class="cp-head" id="cpHead"></span><div id="cpDots">${dotsHtml()}</div></div>
        <span class="cp-time" id="cpTime">${mmss(P.cur)} / ${mmss(P.dur)}</span>
        ${can ? `<a class="cp-dl" href="${esc(call.recordingUrl)}" download title="Download the recording" aria-label="Download the recording">${svg('down')}</a>` : ''}
      </div>
      <div class="cp-key" id="cpKey">${keyHtml()}</div>`;
    if (!P.audio) {
      P.audio = new Audio();
      P.audio.preload = 'none';
      P.audio.addEventListener('timeupdate', tick);
      P.audio.addEventListener('play', () => setIcon(true));
      P.audio.addEventListener('pause', () => { setIcon(false); setBusy(false); });
      P.audio.addEventListener('ended', () => { setIcon(false); setBusy(false); });
      // the real length, from the file's header (the first bytes): the stretches and the marks are placed on it
      P.audio.addEventListener('loadedmetadata', () => { if (isFinite(P.audio.duration) && P.audio.duration > 0) { P.dur = P.audio.duration; refreshPlayer(); } });
      P.audio.addEventListener('waiting', () => setBusy(true));
      P.audio.addEventListener('playing', () => setBusy(false));
      P.audio.addEventListener('error', () => {
        if (!P.audio.getAttribute('src')) return;   // stop() clears it: not an error
        setBusy(false);
        const b = byId('cpBtn');
        if (b) { b.disabled = true; b.title = 'The recording could not be loaded'; }
        if (window.toast) window.toast('The recording could not be loaded');
      });
    }
    tick();
  }

  function refreshPlayer() {
    const bars = byId('cpBars'), dots = byId('cpDots'), key = byId('cpKey'), wave = byId('cpWave');
    if (bars) bars.innerHTML = barsHtml();
    if (dots) dots.innerHTML = dotsHtml();
    if (key) key.innerHTML = keyHtml();
    if (wave) {   // the stretches are placed on the length the recording really has
      wave.querySelector('.cp-bands')?.remove();
      const bands = bandsHtml();
      if (bands) bars?.insertAdjacentHTML('afterend', bands);
      wave.classList.toggle('has-bands', !!bands);
    }
    tick();
  }

  // a spinner on the play button from the click until the sound starts, and while it buffers: the wait is the recording loading, not a stuck player
  function setBusy(on) {
    const b = byId('cpBtn');
    if (!b) return;
    b.classList.toggle('busy', on);
    if (on) b.setAttribute('aria-busy', 'true'); else b.removeAttribute('aria-busy');
  }

  function setIcon(playing) {
    const b = byId('cpBtn');
    if (b) { b.innerHTML = svg(playing ? 'pause' : 'play'); b.setAttribute('aria-label', playing ? 'Pause' : 'Play the recording'); }
  }

  // the playhead, the played part of the waveform, the time, and the bubble being spoken
  function tick() {
    const t = P.audio && P.ready ? P.audio.currentTime : P.cur;
    P.cur = t;
    const head = byId('cpHead');
    if (head) head.style.left = Math.min(100, t / P.dur * 100) + '%';
    const time = byId('cpTime');
    if (time) time.textContent = `${mmss(t)} / ${mmss(P.dur)}`;
    const wave = byId('cpWave');
    if (wave?.hasAttribute('role')) { wave.setAttribute('aria-valuemax', String(Math.round(P.dur))); wave.setAttribute('aria-valuenow', String(Math.round(t))); wave.setAttribute('aria-valuetext', `${mmss(t)} of ${mmss(P.dur)}`); }
    const done = Math.floor(t / P.dur * BARS);
    document.querySelectorAll('#cpBars i').forEach((b, i) => b.classList.toggle('done', i < done));
    // the line being spoken: the latest, of the transcript and of the team member's part, that has started (the transcript counts from the audio stream, the recording from the answer)
    const lines = view?.call?.transcript || [], o = off();
    let n = 0, pn = -1, best = -1;
    if (P.audio && !P.audio.paused) {
      lines.forEach((l, i) => { if (!isKey(l) && l.atMs / 1000 <= t - o + 0.2 && l.atMs > best) { n = i + 1; pn = -1; best = l.atMs; } });
      (view?.person || []).forEach((p, i) => { if (p.startMs / 1000 <= t - o + 0.2 && p.startMs > best) { pn = i; n = 0; best = p.startMs; } });
    }
    if (n !== P.line || pn !== P.pline) {
      byId('cvL' + P.line)?.classList.remove('playing');
      byId('cvP' + P.pline)?.classList.remove('playing');
      if (n) byId('cvL' + n)?.classList.add('playing');
      if (pn >= 0) byId('cvP' + pn)?.classList.add('playing');
      P.line = n;
      P.pline = pn;
    }
  }

  // the recording plays as the browser streams it (the endpoint answers range requests): sound in about a second, whatever its length (D29).
  // It used to be downloaded whole and decoded for its waveform before anything played: seconds of silence over the internet. The waveform stays the estimate.
  function ensureAudio() {
    if (P.ready) return Promise.resolve(true);
    const url = view?.call?.recordingUrl;
    if (!url) return Promise.resolve(false);
    P.audio.src = url;
    P.ready = true;
    return Promise.resolve(true);
  }

  async function seek(t, play = true) {
    if (!view?.call?.recordingUrl) return;
    if (!await ensureAudio()) return;
    const a = P.audio, to = Math.max(0, Math.min(P.dur - 0.1, t));
    const go = () => { try { a.currentTime = to; } catch { /* not seekable yet */ } if (play) a.play().catch(() => {}); tick(); };
    if (play && a.readyState < 3) setBusy(true);   // not enough of it here yet to start: the spinner shows until 'playing'
    if (a.readyState >= 1) { go(); return; }
    // nothing loaded yet (preload is "none"): play() starts the streaming itself, load() fetches only the header for a seek while paused; the place is set when the length is known
    a.addEventListener('loadedmetadata', go, { once: true });
    if (play) a.play().catch(() => {}); else a.load();
  }

  async function toggle() {
    if (!view?.call?.recordingUrl) return;
    if (P.audio && P.ready && !P.audio.paused) { P.audio.pause(); return; }
    await seek(P.cur, true);
  }

  function stop() {
    P.token++;
    if (P.audio) { P.audio.pause(); P.audio.removeAttribute('src'); try { P.audio.load(); } catch { /* nothing loaded */ } }
    Object.assign(P, { ready: false, cur: 0, line: 0, pline: -1 });
  }

  /* ---------------- summary line and conversation ---------------- */

  function renderQuick(r) {
    const box = byId('callQuick');
    if (!box) return;
    const all = String(r?.summary || '').trim();
    const first = String(r?.quick_summary || '').trim() || (/^[\s\S]*?[.!?](?=\s|$)/.exec(all)?.[0] || all);
    if (!first) { box.hidden = true; return; }
    const rest = all && all !== first ? (all.startsWith(first) ? all.slice(first.length).trim() : all) : '';
    box.innerHTML = `${svg('spark')}<b>${esc(first)}</b>${rest ? `<button type="button" class="cq-more" data-cq-more>More</button><div class="cq-full" hidden>${esc(rest)}</div>` : ''}`;
    box.hidden = false;
  }

  // Where the call was passed to a person and where it came back, on the transcript's clock (ms). With the recording of the whole call the stretches say when; with only our own
  // recording (or none) there is the moment the call was passed on and how the ring ended, and the person's part is said to be missing from the recording.
  function transferMarks(call) {
    const tr = call?.transfer;
    if (!tr) return [];
    const team = tr.label || tr.name || 'the team', o = offOf(call) * 1000, segs = segsOf(call);
    const first = segs.find(s => s.who !== 'assistant'), person = segs.find(s => s.who === 'person');
    if (!first)
      return [{ t: tr.atMs, text: `Passed to ${team}${tr.outcome ? ` · ${OUTCOME[tr.outcome] || tr.outcome}` : ''}${tr.outcome === 'completed' && tr.seconds ? `, talked ${tr.seconds} s (not in this recording)` : ''}` }];
    const marks = [{ t: first.fromMs - o, text: `Passed to ${team}${tr.outcome && tr.outcome !== 'completed' ? ` · ${OUTCOME[tr.outcome] || tr.outcome}` : ''}` }];
    if (person) marks.push({ t: person.fromMs - o, text: `Answered${tr.seconds ? ` · talked ${tr.seconds} s` : ''}` });
    const back = segs.find(s => s.who === 'assistant' && s.fromMs >= first.toMs - 50);
    if (back) marks.push({ t: back.fromMs - o, text: `Back with ${call.persona || 'the assistant'}` });
    return marks;
  }

  function renderConvo() {
    const box = byId('convoBox');
    const lines = view?.call?.transcript || [];
    if (!box || !lines.length) return;
    const name = view.call.persona || 'Assistant', can = !!view.call.recordingUrl, o = off();
    const clock = ms => mmss(ms / 1000 + o);
    const items = lines.map((l, i) => ({ t: l.atMs, o: 0, l, n: i + 1 }))
      .concat(toolsOf(view.call).map(tool => ({ t: tool.atMs, o: 1, tool })))
      .concat((view.person || []).map((p, i) => ({ t: p.startMs, o: 0, p, i })))
      .concat(transferMarks(view.call).map(m => ({ t: m.t, o: -1, m })))
      .sort((x, y) => x.t - y.t || x.o - y.o);
    box.innerHTML = `<div class="cv">${items.map(it => {
      if (it.m) return `<div class="cv-sys transfer"><i></i>${esc(it.m.text)} · ${clock(it.t)}</div>`;
      if (it.tool) return `<div class="cv-sys tool"><i></i>${esc(toolLabel(it.tool))} · ${clock(it.t)}</div>`;
      if (it.p) {   // the team member's words, and the caller's to them: from the second transcript of the whole recording; their numbers continue the transcript's, as the review's do
        const { p, i } = it, at = p.startMs / 1000, team = p.who === 'person';
        return `<div class="cv-msg ${team ? 'team' : 'caller'}" id="cvP${i}">
          ${can ? `<button type="button" class="cv-play" data-cp-seek="${at}" aria-label="Play from ${clock(p.startMs)}" title="Play from ${clock(p.startMs)}">${svg('play')}</button>` : ''}
          <div class="cv-bub"><small>${lines.length + i + 1} · ${team ? 'Team member' : 'Caller'} · ${clock(p.startMs)}</small>${esc(p.text)}<span class="cv-slot"></span></div></div>`;
      }
      const { l, n } = it, at = l.atMs / 1000;
      if (isKey(l) || (l.who !== 'agent' && l.who !== 'caller'))
        return `<div class="cv-sys key" id="cvL${n}"><i></i>${n} · ${esc(nice(l.note) || l.text)}${l.text && l.note ? ` (${esc(l.text)})` : ''} · ${clock(l.atMs)}</div>`;
      const who = l.who === 'agent' ? 'nova' : 'caller';
      return `<div class="cv-msg ${who}" id="cvL${n}">
        ${can ? `<button type="button" class="cv-play" data-cp-seek="${at}" aria-label="Play from ${clock(l.atMs)}" title="Play from ${clock(l.atMs)}">${svg('play')}</button>` : ''}
        <div class="cv-bub"><small>${n} · ${esc(who === 'nova' ? name : 'Caller')} · ${clock(l.atMs)}</small>${esc(l.text)}<span class="cv-slot"></span></div></div>`;
    }).join('')}</div>`;
  }

  // The team member's part in words (a second transcript of the whole recording, on the transcript's clock). It arrives after the drawer is open: the conversation and the player are drawn again.
  async function loadTeamPart(enc, my) {
    try {
      const r = await fetch(`/api/calls/${enc}/team-part`, { credentials: 'same-origin' });
      if (!r.ok || my !== token) return;
      const d = await r.json();
      if (my !== token || !d.available || !(d.lines || []).length) return;
      view.person = d.lines;
      view.marks = marksOf(view.call, view.checks || [], view.a?.review, view.person);   // a finding can be on a line of the part
      P.bars = estimatedBars(view.call, P.dur);
      renderConvo();
      if (view.a) markConvo(view.checks || [], view.a.review || {});
      refreshPlayer();
    } catch { /* the conversation stays without the team member's part */ }
  }

  // the lines the review found something on: an amber or red edge, the finding under the words, and what the second transcript heard
  function markConvo(checks, r) {
    const worst = {};
    checks.filter(k => k.s !== 'pass' && k.line).concat(notesOf(r)).forEach(k => (worst[k.line] = worst[k.line] || []).push(k));
    const base = (view?.call?.transcript || []).length;
    Object.entries(worst).forEach(([n, ks]) => {
      const el = byId('cvL' + n) || (n > base ? byId('cvP' + (n - base - 1)) : null);   // a line after the transcript's is one of the team member's part
      if (!el) return;
      el.classList.add(ks.some(k => k.s === 'fail') ? 'fail' : ks.some(k => k.s === 'warn') ? 'warn' : 'good');
      const slot = el.querySelector('.cv-slot');
      const html = ks.map(k => `<span class="cv-flag ${k.s}">${esc(k.t)}</span>${k.second ? `<span class="cv-alt">Second transcript: “${esc(k.second)}”</span>` : ''}`).join('');
      if (slot) slot.innerHTML = html; else el.insertAdjacentHTML('beforeend', ` · ${esc(ks[0].t)}`);
    });
  }

  // open the Conversation tab on a line (and play from it)
  function goLine(n, play) {
    const lines = view?.call?.transcript || [];
    const line = lines[n - 1], pi = n - lines.length - 1, person = line ? null : (view?.person || [])[pi];   // a line after the transcript's is one of the team member's part
    const atMs = line ? line.atMs : person ? person.startMs : null;
    if (atMs == null) return;
    if (typeof window.drawerTab === 'function') window.drawerTab('convo');
    const el = byId(line ? 'cvL' + n : 'cvP' + pi);
    if (el) {
      el.scrollIntoView({ behavior: 'smooth', block: 'center' });
      el.classList.remove('flash'); void el.offsetWidth; el.classList.add('flash');
    }
    if (play) seek(atMs / 1000 + off() - 0.5, true);
    else { P.cur = atMs / 1000 + off(); tick(); }
  }

  /* ---------------- the AI analysis tab ---------------- */

  function moodHtml(r) {
    const cx = r.caller_experience || {};
    const M = { positive: ['Positive', 'good'], neutral: ['Neutral', 'calm'], negative: ['Negative', 'bad'], mixed: ['Mixed', 'calm'] };
    if (!cx.sentiment && !r.caller_effort?.level) return '';
    const face = (t, c) => `<span class="an-face ${c}">${esc(t)}</span>`;
    const fr = (cx.frustration_lines || []).filter(n => n > 0);
    // upset at the end with lines that show it: from calm to frustrated; lines of frustration in an otherwise calm call: some frustration
    let faces = fr.length && cx.sentiment === 'negative' ? `${face('Neutral', 'calm')}<span>→</span>${face('Frustrated', 'bad')}`
      : fr.length && cx.sentiment !== 'positive' ? face('Some frustration', 'warn')
      : face(...(M[cx.sentiment] || ['Unknown', 'calm']));
    if (r.caller_effort?.level === 'high') faces += face('Had to work hard', 'warn');
    const links = fr.length ? ` ${fr.map(n => `<button class="an-link" type="button" data-an-line="${n}">line ${n}</button>`).join(' ')}` : '';
    return `<div class="an-sec"><h4>Caller mood</h4><div class="an-mood">${faces}<p>${esc(cx.reason || r.caller_effort?.reason || '')}${links}</p></div></div>`;
  }

  function detailRows(r, checks) {
    const doubt = checks.filter(k => k.s !== 'pass' && k.value).map(k => String(k.value).toLowerCase());
    const unsure = v => { const s = String(v).toLowerCase(); return s.length > 2 && doubt.some(d => d.includes(s) || s.includes(d)); };
    const skip = v => v == null || v === '' || v === 'unknown' || (Array.isArray(v) && !v.length) || typeof v === 'object' && !Array.isArray(v);
    const rows = [['Name', r.customer?.name], ['Company', r.customer?.company], ['Phone', r.customer?.phone], ['Email', r.customer?.email], ['Time asked', r.appointment?.time_as_said]]
      .concat(Object.entries(r.flow_form || {}).filter(([k]) => !LEAD.some(([l]) => l === k)).map(([k, v]) => [nice(k), v]))   // the lead fields have their own card
      .filter(([, v]) => !skip(v));
    // the same value under two names (the time asked is also in the desk's own form) is shown once
    const seen = new Set();
    return rows.filter(([, v]) => { const key = String(v).trim().toLowerCase(); if (seen.has(key)) return false; seen.add(key); return true; })
      .map(([k, v]) => { const text = Array.isArray(v) ? v.join(', ') : String(v); return [k, text, unsure(text)]; });
  }

  function detailsHtml(rows) {
    if (!rows.length) return '';
    return `<div class="an-sec"><h4>Details taken</h4><div class="an-details">${rows.map(([k, text, flag]) =>
      `<div class="${flag ? 'flag' : ''}"><span>${esc(k)}</span><b>${esc(text)}${flag ? ' ?' : ''}</b></div>`).join('')}</div></div>`;
  }

  function devHtml(a) {
    const r = a.review || {}, row = a.call || {}, ind = r.indicators || {}, m = a.measured, c = a.conversation;
    const cost = (num(row.ReviewCostUsd) || 0) + (num(row.SecondTranscriptCostUsd) || 0);
    const cell = (k, v) => v == null || v === '' ? '' : `<div><span>${k}</span>${esc(v)}</div>`;
    const scores = ['caller', 'assistant', 'outcome'].map(k => num(ind[k]?.score) == null ? null : `${k} ${num(ind[k].score)}`).filter(Boolean).join(' · ');
    const commitments = (r.commitments || []).map(x => `line ${x.line}: ${x.what}${x.when ? ' (' + x.when + ')' : ''}`);
    const notes = [].concat(row.Status === 'needs_check' && row.CheckNotes ? [row.CheckNotes] : [], a.checks || []);
    return `<details class="an-dev"><summary>For developers: speed, talk share, transcripts, scores, cost</summary>
      <div class="an-devgrid">
        ${m ? cell('Reply speed', `${m.medianResponseSeconds ?? '—'} s median`) + cell('Talk share', `Assistant ${m.assistantTalkPct}%`) + cell('Silence', `${m.silencePct}% · longest ${m.longestGapSeconds} s`) : ''}
        ${c ? cell('Turns', `${c.callerTurns} caller · ${c.lookups} lookups · ${c.keysPressed} keys`) + cell('Recognition', `${c.lowConfidenceTurns} low-confidence turns${a.secondTranscript ? ' · second transcript used' : ''}`) + cell('First audio', c.averageFirstAudioMs != null ? `${c.averageFirstAudioMs} ms average` : '') + cell('Interruptions', `${c.interruptions} · ${c.cutOffReplies} replies cut off`) : ''}
        ${cell('Scores', scores)}${cell('Sentiment', nice(r.caller_experience?.sentiment))}${cell('Lead priority', nice(r.lead_priority?.value))}${cell('Follow-through', nice(r.closure?.likelihood))}
        ${cell('Analysed', row.ReviewedAt ? new Date(row.ReviewedAt).toLocaleString() : '')}${cell('Instructions', a.promptVersion)}${cell('Review cost', isNaN(cost) ? '' : '$' + cost.toFixed(4))}
      </div>
      ${(r.topics || []).length ? `<div class="an-devnote">Topics: ${esc(r.topics.join(', '))}</div>` : ''}
      ${commitments.length ? `<div class="an-devnote">Promises: ${esc(commitments.join(' · '))}</div>` : ''}
      ${notes.length ? `<div class="an-devnote">Checks: ${esc(notes.join('; '))}</div>` : ''}
    </details>`;
  }

  const team = owner => owner === 'bd' ? 'BD team' : owner === 'support' ? 'Support team' : owner === 'caller' ? 'The caller' : '';

  function goalOf(r) {
    const st = r.resolution?.state;
    const p = st === 'resolved' ? ['p-green', 'Done'] : st === 'partly' ? ['p-blue', 'Partly done'] : st === 'not_resolved' ? ['p-red', 'Not done'] : null;
    const fu = (r.follow_ups || []).find(f => f.action);
    const promise = (r.commitments || []).find(x => x.by !== 'caller' && x.what);
    // a review with next_step (instructions 2026-11-20 on) shows it in its own card; an older one keeps its next step here
    const next = r.next_step ? ''
      : fu ? fu.action + (team(fu.owner) ? ` (${team(fu.owner)})` : '')
      : promise ? promise.what + (promise.when ? ` (${promise.when})` : '')
      : yes(r.needs_human?.value) ? r.needs_human.reason : '';
    const notOffered = (r.caller_questions || []).filter(q => q.not_offered && q.question).map(q => q.question);
    return { intent: nice(r.intent?.value), p, reason: r.resolution?.reason, next, notOffered };
  }

  function goalHtml(g) {
    if (!g.intent && !g.p && !g.next) return '';
    return `<div class="an-sec"><h4>What the caller came for</h4>
      <div class="an-goal"><b>${esc(g.intent || 'Not clear')}</b>${g.p ? `<span class="pill ${g.p[0]}">${g.p[1]}</span>` : ''}
        ${g.reason ? `<p>${esc(g.reason)}</p>` : ''}</div>
      ${g.notOffered.length ? `<div class="an-next">Asked for something Nova doesn’t offer: ${esc(g.notOffered.join('; '))}</div>` : ''}
      ${g.next ? `<div class="an-next">Next step: ${esc(g.next)}</div>` : ''}</div>`;
  }

  // Interest shown / Risks / Missed chances: only the cards that have something
  function insightsHtml(r) {
    const card = (cls, icon, title, rows) => rows.length ? `<div class="an-ins ${cls}"><h5>${svg(icon)}${title}</h5><ul>${rows.map(([t, n, better]) =>
      `<li>${esc(t)}${n ? ` <button type="button" class="an-link" data-an-line="${n}">line ${n}</button>` : ''}${better ? `<small>Better: ${esc(better)}</small>` : ''}</li>`).join('')}</ul></div>` : '';
    const html = card('interest', 'spark', 'Interest shown', (r.buying_signals || []).map(b => [b.signal, b.line]))
      + card('risk', 'flag', 'Risks', (r.risks || []).map(k => [k.what, k.line]))
      + card('missed', 'alert', 'Missed chances', (r.missed_opportunities || []).map(m => [m.what, m.line, better(m)]));
    return html ? `<div class="an-insights">${html}</div>` : '';
  }

  function nextStepHtml(r) {
    const n = r.next_step;
    if (!n || !n.firmness) return '';
    const f = { firm: ['p-green', 'Firm'], vague: ['p-gray', 'Vague'], none: ['p-red', 'None'] }[n.firmness] || ['p-gray', nice(n.firmness)];
    const what = n.what || (n.firmness === 'none' ? 'No next step was agreed' : '');
    const sub = [team(n.owner), n.when].filter(Boolean).join(' · ');
    return `<div class="an-sec"><h4>Next step</h4><div class="an-nextstep"><span class="pill ${f[0]}">${f[1]}</span>
      <div><b>${esc(what)}</b>${sub ? `<small>${esc(sub)}</small>` : ''}</div>
      ${typeof window.go === 'function' && n.firmness !== 'firm' ? '<button type="button" class="an-btn" onclick="closeDrawer();go(\'leads\')">Open leads</button>' : ''}</div></div>`;
  }

  // The team member's part of a call passed to a person, reviewed on its own (r.team_review, only for a call that has it): its score, what the caller wanted from them and whether they got it,
  // what was promised, what to look at. It never changes the assistant's score; its line numbers continue the transcript's.
  function teamHtml(r) {
    const t = r.team_review;
    if (!t || typeof t !== 'object') return '';
    const face = (text, cls) => `<span class="an-face ${cls}">${esc(text)}</span>`;
    const link = n => (n > 0 ? `<button class="an-link" type="button" data-an-line="${n}">line ${n}</button>` : '');
    const band = { green: 'good', orange: 'warn', red: 'bad' }[t.score?.band] || 'calm';
    const RES = { resolved: ['Got what they came for', 'good'], partly: ['Got part of what they came for', 'warn'], not_resolved: ['Did not get what they came for', 'bad'] };
    const MOOD = { positive: ['Happy at the end', 'good'], neutral: ['Calm at the end', 'calm'], negative: ['Upset at the end', 'bad'], mixed: ['Mixed at the end', 'warn'] };
    const res = t.handled === false ? ['Not really talked to', 'warn'] : RES[t.resolution?.state];
    const mood = t.handled === false ? null : MOOD[t.caller_mood?.sentiment];
    const promises = (t.promises || []).map(p => `<li><span>${esc(p.what)} · ${p.when ? esc(p.when) : '<small>no day or time given</small>'}</span> ${link(p.line)}</li>`).join('');
    const issues = (t.issues || []).map(i => `<li><span>${esc(i.what)} <small>${esc(nice(i.type))}${i.severity ? ' · ' + esc(i.severity) : ''}</small></span> ${link(i.line)}</li>`).join('');
    const score = typeof t.score?.score === 'number' && t.handled !== false ? face(`${t.score.score} / 100`, band) : '';
    return `<div class="an-sec"><h4><span>Team member’s part</span><span>${score}</span></h4>
      <div class="an-mood">${res ? face(res[0], res[1]) : ''}${mood ? face(mood[0], mood[1]) : ''}
        <p>${esc(t.summary || '')}${t.wanted ? `<br><small>The caller wanted: ${esc(t.wanted)}</small>` : ''}${t.resolution?.reason ? `<br><small>${esc(t.resolution.reason)} ${(t.resolution.evidence || []).slice(0, 3).map(link).join(' ')}</small>` : ''}</p></div>
      ${promises ? `<h4 style="margin-top:12px">Promised</h4><ul class="an-tlist">${promises}</ul>` : ''}
      ${issues ? `<h4 style="margin-top:12px">To look at</h4><ul class="an-tlist">${issues}</ul>` : ''}
      ${t.needs_look?.value ? `<div class="an-next">A manager should read this part${t.needs_look.reason ? `: ${esc(t.needs_look.reason)}` : ''}</div>` : ''}</div>`;
  }

  function fixHtml(r, level) {
    const d = r.diagnosis;
    if (level === 'done' || !d || !d.root_cause || d.root_cause === 'none') return '';
    return `<div class="an-sec"><h4>Why it happened and what to change</h4><div class="an-fix">
      <div><span>Cause</span><div><b>${esc(nice(d.root_cause))}</b>${d.explanation ? ` · ${esc(d.explanation)}` : ''}</div></div>
      ${d.fix ? `<div><span>Change</span><div>${esc(d.fix)}${d.fix_where && d.fix_where !== 'none' ? `<span class="an-where">${esc(nice(d.fix_where))}</span>` : ''}</div></div>` : ''}</div></div>`;
  }

  // the lead card (every desk asks for these since 2026-11-20.3; reviews before it had them in the demo and call-back flow forms): who, how big, how soon, what they use now
  const LEAD = [['caller_role', 'Role'], ['size_hint', 'Size'], ['timeline', 'Timeline'], ['current_vendor', 'Current vendor'], ['pain_point', 'Pain point'], ['product_interest', 'Interest']];
  function leadRows(r) {
    const f = r.lead || r.flow_form || {};
    const rows = LEAD.map(([k, label]) => [label, f[k]]).filter(([, v]) => v != null && v !== '' && v !== 'unknown').map(([k, v]) => [k, nice(v)]);
    return rows.length ? [['Name', r.customer?.name], ['Company', r.customer?.company]].filter(([, v]) => v).concat(rows) : [];
  }

  function render(box, a, call) {
    const r = a.review || {};
    const checks = checksOf(a, call);
    const v = verdictOf(a, call);
    view = { ...view, call, a, v, checks, marks: marksOf(call, checks, r, view?.person || []) };
    const passed = checks.filter(k => k.s === 'pass').length;
    const canPlay = !!call?.recordingUrl;
    const lead = leadRows(r);
    const doubtful = new Set(detailRows(r, checks).filter(([, , flag]) => flag).map(([k]) => k));   // a name or company the two transcripts heard differently

    renderQuick(r);
    refreshPlayer();
    markConvo(checks, r);

    // the drawer's Overview tab shows the verdict in one line; a click opens this tab
    const top = byId('anTop');
    if (top) top.innerHTML = `<button type="button" class="an-mini ${v.level}" onclick="drawerTab('analysis')"><span class="an-badge">${VERDICT[v.level]}</span><b>${esc(v.head)}</b></button>`;

    box.innerHTML = `<div class="an">
      <div class="an-verdict ${v.level}"><span class="an-badge">${VERDICT[v.level]}</span><h3>${esc(v.head)}</h3>
        ${v.why ? `<p>${esc(v.why)}</p>` : ''}
        ${v.note ? `<p><b>Check:</b> ${esc(v.note)}</p>` : ''}
        ${v.todo ? `<div class="an-todo"><b>To do:</b> ${esc(v.todo)}</div>` : ''}
      </div>
      ${stripHtml(r)}
      ${insightsHtml(r)}
      ${goalHtml(goalOf(r))}
      ${nextStepHtml(r)}
      ${teamHtml(r)}
      ${fixHtml(r, v.level)}
      ${lead.length ? `<div class="an-sec"><h4>Lead</h4><div class="an-details">${lead.map(([k, val]) => `<div class="${doubtful.has(k) ? 'flag' : ''}"><span>${esc(k)}</span><b>${esc(val)}${doubtful.has(k) ? ' ?' : ''}</b></div>`).join('')}</div></div>` : ''}
      ${moodHtml(r)}
      <div class="an-sec"><h4><span>Checks</span><span>${passed} of ${checks.length} passed</span></h4>
        ${num(r.indicators?.assistant?.score) == null ? '' : `<div class="an-q"><span>Nova quality</span><div class="bar"><i style="width:${Math.max(2, Math.min(100, num(r.indicators.assistant.score)))}%"></i></div><b>${num(r.indicators.assistant.score)}</b></div>`}
        <ul class="an-checks">${checks.map(k => `<li>${svg(CHECK[k.s][0], CHECK[k.s][1])}<span>${esc(k.t)}${k.ev ? `<small>${esc(k.ev)}</small>` : ''}</span>
          ${k.line ? `<span>${k.s !== 'pass' && canPlay ? `<button type="button" class="an-link" data-an-line="${k.line}" data-an-play>Play the moment</button> ` : ''}<button type="button" class="an-link" data-an-line="${k.line}">line ${esc(k.line)}</button></span>` : '<span></span>'}</li>`).join('')}</ul></div>
      ${detailsHtml(detailRows(r, checks).filter(([k]) => !lead.some(([l]) => l === k)))}
      ${devHtml(a)}
    </div>`;
  }

  /* ---------------- the call report ---------------- */

  // The team member's part for the report: the review of it (score, what was promised, what to look at) and its words, numbered after the transcript's like the review's own. Empty for a call without that part.
  function teamSection(c, r, person) {
    const t = r.team_review, hasReview = t && typeof t === 'object';
    if (!hasReview && !person.length) return '';
    const base = (c.transcript || []).length;
    const RES = { resolved: 'Got what they came for', partly: 'Got part of what they came for', not_resolved: 'Did not get what they came for' };
    const MOOD = { positive: 'happy at the end', neutral: 'calm at the end', negative: 'upset at the end', mixed: 'mixed at the end' };
    const head = hasReview ? [t.handled === false ? 'Not really talked to' : RES[t.resolution?.state], t.handled === false ? '' : MOOD[t.caller_mood?.sentiment],
      typeof t.score?.score === 'number' && t.handled !== false ? `score ${t.score.score} / 100` : ''].filter(Boolean).join(' · ') : '';
    const line = n => (n > 0 ? ` <small>(line ${n})</small>` : '');
    return `<h2>Team member’s part</h2>
      ${hasReview ? `<p>${head ? `<b>${esc(head)}</b><br>` : ''}${esc(t.summary || '')}${t.wanted ? `<br><small>The caller wanted: ${esc(t.wanted)}</small>` : ''}</p>
        ${(t.promises || []).length ? `<ul>${t.promises.map(p => `<li><span class="m pass">+</span>Promised: ${esc(p.what)}${p.when ? ` · ${esc(p.when)}` : ' · no day or time given'}${line(p.line)}</li>`).join('')}</ul>` : ''}
        ${(t.issues || []).length ? `<ul>${t.issues.map(i => `<li><span class="m ${i.severity === 'high' ? 'fail' : 'warn'}">!</span>${esc(i.what)} <small>${esc(nice(i.type))}${i.severity ? ` · ${esc(i.severity)}` : ''}</small>${line(i.line)}</li>`).join('')}</ul>` : ''}
        ${t.needs_look?.value ? `<p><b class="warn">A manager should read this part</b>${t.needs_look.reason ? `: ${esc(t.needs_look.reason)}` : ''}</p>` : ''}` : ''}
      ${person.length ? `<table>${person.map((p, i) => `<tr><td class="n">${base + i + 1} · ${mmss(p.startMs / 1000)}</td><td class="n"><b>${p.who === 'person' ? 'Team member' : 'Caller'}</b></td><td>${esc(p.text)}</td></tr>`).join('')}</table>` : ''}`;
  }

  // one page with the call, its verdict, checks, details and transcript, downloaded as an HTML file that prints (or saves as PDF) cleanly
  window.callReport = function () {
    if (!view?.call) return;
    const c = view.call, a = view.a, r = a?.review || {}, v = view.v, checks = view.checks || [];
    const lead = a ? leadRows(r) : [];
    const g = a ? goalOf(r) : null, rows = a ? detailRows(r, checks).filter(([k]) => !lead.some(([l]) => l === k)) : [];
    const flags = {};
    checks.filter(k => k.s !== 'pass' && k.line).forEach(k => (flags[k.line] = flags[k.line] || []).push(k));
    const name = c.persona || 'Assistant';
    const when = c.startedAt ? new Date(c.startedAt).toLocaleString() : '';
    const tone = { done: '#1D7556', follow: '#2F47C8', early: '#4D5C77', quiet: '#4D5C77', problem: '#B03247' };
    const mark = { pass: '✓', warn: '!', fail: '✕' };
    const doc = `<!doctype html><html><head><meta charset="utf-8"><title>Call report ${esc(c.caller || '')}</title><style>
      *{box-sizing:border-box}body{margin:0;padding:28px;font:14px/1.5 "Segoe UI",system-ui,sans-serif;color:#0F1B33;background:#fff;max-width:820px}
      h1{font-size:20px;margin:0}h2{font-size:12.5px;letter-spacing:.06em;text-transform:uppercase;color:#5B6A84;margin:22px 0 8px}
      .sub{color:#5B6A84;margin:2px 0 14px}.v{border-radius:12px;padding:12px 14px;border:1px solid}.v b{font-size:16px}.v p{margin:4px 0 0;color:#44526B}
      .badge{display:inline-block;font-size:11px;font-weight:700;letter-spacing:.08em;text-transform:uppercase;color:#fff;border-radius:99px;padding:2px 8px;margin-right:8px}
      ul{margin:0;padding:0;list-style:none}li{padding:5px 0;border-top:1px solid #E5EAF2}li:first-child{border-top:0}
      .m{display:inline-block;width:18px;font-weight:700}.pass{color:#2E9C74}.warn{color:#B9831E}.fail{color:#CF4A5E}small{color:#5B6A84}
      .grid{display:grid;grid-template-columns:repeat(3,1fr);gap:8px 16px}.grid span{display:block;font-size:12px;color:#5B6A84}
      table{width:100%;border-collapse:collapse}td{vertical-align:top;padding:5px 6px;border-top:1px solid #E5EAF2}td.n{color:#5B6A84;white-space:nowrap;width:1%}
      tr.warn td{background:#FBF3E3}tr.fail td{background:#FBECEE}.f{display:block;font-size:12.5px;font-weight:600}
      .print{position:fixed;top:16px;right:16px;border:0;background:#3E5BEF;color:#fff;border-radius:99px;padding:8px 14px;font:inherit;cursor:pointer}
      @media print{.print{display:none}body{padding:0}}</style></head><body>
      <button class="print" onclick="print()">Print / save as PDF</button>
      <h1>Call ${esc(c.caller || '')}</h1>
      <p class="sub">${esc([nice(c.flow), when, c.durationSeconds ? mmss(c.durationSeconds) : '', nice(c.status)].filter(Boolean).join(' · '))}</p>
      ${v ? `<div class="v" style="border-color:${tone[v.level]};background:${tone[v.level]}14"><span class="badge" style="background:${tone[v.level]}">${VERDICT[v.level]}</span><b>${esc(v.head)}</b>${v.why ? `<p>${esc(v.why)}</p>` : ''}${v.note ? `<p><b>Check:</b> ${esc(v.note)}</p>` : ''}${v.todo ? `<p><b>To do:</b> ${esc(v.todo)}</p>` : ''}</div>` : '<p class="sub">This call has not been analysed.</p>'}
      ${r.summary ? `<h2>Summary</h2><p>${esc(r.summary)}</p>` : ''}
      ${g && (g.intent || g.next) ? `<h2>What the caller came for</h2><p><b>${esc(g.intent || 'Not clear')}</b>${g.p ? ` · ${g.p[1]}` : ''}${g.reason ? `<br><small>${esc(g.reason)}</small>` : ''}${g.next ? `<br>Next step: ${esc(g.next)}` : ''}${g.notOffered.length ? `<br><small>Asked for something not offered: ${esc(g.notOffered.join('; '))}</small>` : ''}</p>` : ''}
      ${r.next_step?.firmness ? `<h2>Next step</h2><p><b>${esc(nice(r.next_step.firmness))}</b> · ${esc(r.next_step.what || 'No next step was agreed')}${r.next_step.when ? ` · ${esc(r.next_step.when)}` : ''}${team(r.next_step.owner) ? ` · ${esc(team(r.next_step.owner))}` : ''}</p>` : ''}
      ${v && v.level !== 'done' && r.diagnosis?.root_cause && r.diagnosis.root_cause !== 'none' ? `<h2>Why it happened and what to change</h2><p><b>${esc(nice(r.diagnosis.root_cause))}</b>${r.diagnosis.explanation ? ` · ${esc(r.diagnosis.explanation)}` : ''}${r.diagnosis.fix ? `<br>Change: ${esc(r.diagnosis.fix)}${r.diagnosis.fix_where && r.diagnosis.fix_where !== 'none' ? ` <small>(${esc(nice(r.diagnosis.fix_where))})</small>` : ''}` : ''}</p>` : ''}
      ${(r.buying_signals || []).length || (r.missed_opportunities || []).length ? `<h2>Interest and missed chances</h2><ul>${(r.buying_signals || []).map(b => `<li><span class="m pass">+</span>${esc(b.signal)} <small>(line ${b.line})</small></li>`).join('')}${(r.missed_opportunities || []).map(m => `<li><span class="m warn">!</span>${esc(m.what)} <small>(line ${m.line})</small>${better(m) ? `<br><small style="margin-left:18px">Better: ${esc(better(m))}</small>` : ''}</li>`).join('')}</ul>` : ''}
      ${a && leadRows(r).length ? `<h2>Lead</h2><div class="grid">${leadRows(r).map(([k, t]) => `<div><span>${esc(k)}</span><b>${esc(t)}</b></div>`).join('')}</div>` : ''}
      ${checks.length ? `<h2>Checks</h2><ul>${checks.map(k => `<li><span class="m ${k.s}">${mark[k.s]}</span>${esc(k.t)}${k.line ? ` <small>(line ${k.line})</small>` : ''}${k.ev ? `<br><small style="margin-left:18px">${esc(k.ev)}</small>` : ''}</li>`).join('')}</ul>` : ''}
      ${rows.length ? `<h2>Details taken</h2><div class="grid">${rows.map(([k, t, f]) => `<div><span>${esc(k)}</span><b${f ? ' class="warn"' : ''}>${esc(t)}${f ? ' ?' : ''}</b></div>`).join('')}</div>` : ''}
      ${(c.transcript || []).length ? `<h2>Conversation</h2><table>${c.transcript.map((l, i) => {
        const n = i + 1, ks = flags[n] || [], cls = ks.some(k => k.s === 'fail') ? 'fail' : ks.length ? 'warn' : '';
        const who = isKey(l) ? 'Key' : l.who === 'agent' ? name : nice(l.who);
        return `<tr class="${cls}"><td class="n">${n} · ${mmss(l.atMs / 1000)}</td><td class="n"><b>${esc(who)}</b></td><td>${esc(isKey(l) ? (nice(l.note) || l.text) : l.text)}${ks.map(k => `<span class="f ${k.s}">${esc(k.t)}</span>${k.second ? `<small>Second transcript: “${esc(k.second)}”</small>` : ''}`).join('')}</td></tr>`;
      }).join('')}</table>` : ''}
      ${teamSection(c, r, view.person || [])}
      <p class="sub" style="margin-top:22px">Exported ${esc(new Date().toLocaleString())}${a?.promptVersion ? ` · review instructions ${esc(a.promptVersion)}` : ''}</p>
      </body></html>`;
    const link = document.createElement('a');
    link.href = URL.createObjectURL(new Blob([doc], { type: 'text/html' }));
    link.download = `call-report-${String(c.callSid || 'call').slice(-6)}.html`;
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 1000);
    if (window.toast) window.toast('Call report downloaded');
  };

  // The call's data as one JSON file (the call's record with its transcript and recording facts, the review, the checks, the team member's part): to keep, or to send to whoever looks at the call
  window.callData = function () {
    if (!view?.call) return;
    const out = { exportedAt: new Date().toISOString(), call: view.call, analysis: view.a || null, checks: view.checks || [], teamPart: view.person || [] };
    const link = document.createElement('a');
    link.href = URL.createObjectURL(new Blob([JSON.stringify(out, null, 2)], { type: 'application/json' }));
    link.download = `call-data-${String(view.call.callSid || 'call').slice(-6)}.json`;
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 1000);
    if (window.toast) window.toast('Call data downloaded');
  };

  /* ---------------- clicks, loading ---------------- */

  // one listener on the drawer (the element stays; its content is replaced for each call)
  function wire() {
    const d = byId('drawer');
    if (!d || d.dataset.anWired) return;
    d.dataset.anWired = '1';
    d.addEventListener('click', e => {
      if (!view) return;
      const q = s => e.target.closest(s);
      let el;
      if (q('[data-cp-toggle]')) { toggle(); return; }
      if ((el = q('[data-cp-mark]'))) {
        const n = +el.dataset.cpMark;
        // with no recording a moment opens its line; with one it plays (and the line is shown when the conversation is open)
        if (!view.call?.recordingUrl) { goLine(n, false); return; }
        if (byId('dp-convo') && !byId('dp-convo').hidden) goLine(n, false);
        seek(+el.dataset.cpAt + off() - 0.5, true);
        return;
      }
      if ((el = q('[data-cp-seek]'))) { seek(+el.dataset.cpSeek + off() - 0.3, true); return; }
      if ((el = q('[data-cp-wave]'))) { const b = el.getBoundingClientRect(); seek((e.clientX - b.left) / b.width * P.dur, true); return; }
      if ((el = q('[data-cq-more]'))) { const full = el.nextElementSibling; full.hidden = !full.hidden; el.textContent = full.hidden ? 'More' : 'Less'; return; }
      if ((el = q('[data-an-line]'))) { goLine(+el.dataset.anLine, el.hasAttribute('data-an-play')); }
    });
    // the waveform from the keyboard: arrows move 5 seconds, space or enter plays or pauses
    d.addEventListener('keydown', e => {
      if (!view || !e.target.closest('[data-cp-wave]')) return;
      const playing = P.audio && P.ready && !P.audio.paused;
      if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') { e.preventDefault(); seek(P.cur + (e.key === 'ArrowRight' ? 5 : -5), playing); }
      else if (e.key === ' ' || e.key === 'Enter') { e.preventDefault(); toggle(); }
    });
  }

  function show(box, html) { box.innerHTML = html; }

  async function refresh(enc, my, box, polls, call) {
    let r;
    try { r = await fetch(API + enc, { credentials: 'same-origin' }); } catch { if (my === token) show(box, '<div class="an-msg an-err">The analysis could not be loaded.</div>'); return; }
    if (my !== token) return;
    if (r.status === 401) { location.href = '/login'; return; }
    if (r.status === 403) { show(box, '<div class="empty">You do not have access to this analysis.</div>'); return; }
    if (r.ok) { const a = await r.json(); if (my === token) render(box, a, call); return; }
    if (r.status === 503) { show(box, '<div class="empty">Call analysis is not set up on this server.</div>'); return; }
    if (r.status !== 404) { show(box, '<div class="an-msg an-err">The analysis could not be loaded.</div>'); return; }

    // not analysed yet: where is it?
    let s;
    try { s = await (await fetch(API + enc + '/status', { credentials: 'same-origin' })).json(); } catch { s = { state: 'idle' }; }
    if (my !== token) return;
    const button = text => `<div class="an-run"><button class="btn-primary" id="analyseBtn" type="button">${text}</button><span class="an-msg">Listens to the recording and reviews the whole call. Takes about 20 seconds.</span></div>`;
    if (s.state === 'running') {
      const stage = (s.stages || []).find(x => x.status === 'pending' || x.status === 'running');
      show(box, `<div class="an-msg">Analysing… ${stage ? esc(String(stage.stage).replaceAll('_', ' ')) : ''}</div>`);
      const open = byId('drawer')?.classList.contains('open') || byId('backdrop')?.classList.contains('open');
      if (open && polls < 120) setTimeout(() => { if (my === token) refresh(enc, my, box, polls + 1, call); }, 3000);
      return;
    }
    if (s.state === 'skipped') { show(box, `<div class="empty">This call was not analysed: ${esc(s.reason || 'it does not apply')}.</div>`); return; }
    const failed = s.state === 'failed';
    show(box, (failed ? `<div class="an-msg an-err" style="margin-bottom:8px">The analysis failed: ${esc(s.error)}</div>` : '') + button(failed ? 'Try again' : 'Analyse this call'));
    byId('analyseBtn').onclick = async e => {
      e.target.disabled = true;
      let run;
      try { run = await fetch(API + enc + '/run', { method: 'POST', credentials: 'same-origin' }); } catch { run = null; }
      if (my !== token) return;
      if (run && run.status === 401) { location.href = '/login'; return; }
      if (run && run.status === 403) { show(box, '<div class="empty">You do not have access to this analysis.</div>'); return; }
      if (!run || (!run.ok && run.status !== 202)) {
        let msg = 'The analysis could not be started.';
        try { msg = (await run.json()).error || msg; } catch { /* keep the default */ }
        show(box, `<div class="an-msg an-err">${esc(msg)}</div>`);
        return;
      }
      show(box, '<div class="an-msg">Analysing…</div>');
      setTimeout(() => { if (my === token) refresh(enc, my, box, 0, call); }, 1500);
    };
  }

  window.callPlayer = { stop };

  // sid: the call's SID already encoded for a URL (as openCall has it); call: the call details the drawer was filled from (transcript with times, tools, recording)
  window.loadAnalysis = function (sid, call) {
    style();
    wire();
    stop();
    const my = ++token;
    view = { call: call || null, a: null, v: null, checks: [], marks: marksOf(call, [], null), person: [] };
    P.dur = durationOf(call);
    P.bars = estimatedBars(call, P.dur);
    renderPlayer();
    renderConvo();
    if (segsOf(call).some(s => s.who === 'person')) loadTeamPart(sid, my);
    const box = byId('analysisBox');
    if (!box) return;
    show(box, '<div class="empty">Loading analysis…</div>');
    refresh(sid, my, box, 0, call || null);
  };
})();
