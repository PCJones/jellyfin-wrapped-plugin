// Custom slide "months": bar chart of the hours per month. Hand-tuned sequence, therefore not built from standard blocks:
// bars → pause → peak month turns green → headline → hours + quip → title → remaining numbers → line "typical user" → line "last year"
registerSlide('months', ({ stats, year }) => {
  const tl = stats.timeline, now = tl[year], last = tl[year - 1];
  if (now.filter(h => h >= .5).length < 3) return null;   // needs at least 3 active months
  const peakOf = a => a.indexOf(Math.max(...a)), peak = peakOf(now);
  const above = now.filter((h, i) => h > tl.server_median[i]).length;
  const quip = now[peak] >= 40 ? 'Grüße an dein Sofa.' : now[peak] >= 15 ? 'Gemütlich.' : 'Immerhin.';
  const compare = above === 12 ? 'Du hast jeden Monat mehr geguckt als der typische User.' : above === 0 ? 'Der typische User hat jeden Monat mehr geguckt als du.' : `In ${above} von 12 Monaten hast du mehr geguckt als der typische User.`;
  const compareQuip = above === 12 ? 'Respekt.' : above === 0 ? 'Qualität statt Quantität.' : above >= 8 ? 'Ziemlich konstant.' : '';
  return slide(`<div class="kicker" data-kick="7000">Dein Jahr in Monaten</div>
    ${timeline(tl)}<i hidden class="peakmark" data-auto="3900"></i><i hidden class="valsmark" data-auto="8000" data-hold="1800"></i><i hidden class="medline" data-auto="10000" data-hold="2700"></i>${last ? '<i hidden class="y25line" data-auto="14800" data-hold="2700"></i>' : ''}
    <div class="peaktxt"><h2 data-auto="5000" data-reserve="3900">Der ${MONL[peak]} gehörte dir.</h2>
      <div class="note" data-auto="6000" data-reserve="3900">${nf(Math.round(now[peak]))} Stunden. ${quip}</div></div>
    <div class="addl medtxt" data-auto="12800" data-reserve="3900"><i style="background:#2de2e6"></i><div><b>${compare}</b>
      ${compareQuip}</div></div>
    ${last ? `<div class="addl y25txt" data-auto="17600" data-reserve="3900"><i style="background:#ffd23f"></i><div><b>${year - 1} war der ${MONL[peakOf(last)]} dein meistgeguckter Monat.</b></div></div>` : ''}<i hidden class="paced"></i>`);
});
