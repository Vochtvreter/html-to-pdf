"""Charts for run.py results. usage: python3 plot.py main.jsonl [ablation.jsonl] --out charts/"""
import argparse, json, os
import matplotlib; matplotlib.use('Agg')
import matplotlib.pyplot as plt

SERIES = [  # config, label, color, dash
    ('ours', 'Our service', '#257de0', '-'),
    ('g840-tuned', 'Gotenberg 8.40 tuned', '#f47230', '-'),
    ('g840-default', 'Gotenberg 8.40 standard', '#f47230', (0, (4, 3))),
    ('g826-tuned', 'Gotenberg 8.26 tuned', '#00b894', '-'),
    ('g826-default', 'Gotenberg 8.26 standard', '#00b894', (0, (4, 3))),
]
LIMITS = [('4cpu', '4 CPU, no memory limit'), ('2cpu-1g', '2 CPU, 1 GB memory')]
TEXT, TEXT2, GRID = '#191919', '#666666', '#e6e6e6'
plt.rcParams.update({'font.size': 13, 'axes.edgecolor': GRID, 'axes.labelcolor': TEXT2, 'xtick.color': TEXT2,
                     'ytick.color': TEXT2, 'axes.titlecolor': TEXT, 'font.family': 'DejaVu Sans'})

def load(p): return [json.loads(l) for l in open(p) if l.strip()]

def metric_fig(rows, key, title, ylabel, path, fmt=lambda v: v, ymax=None, note=None):
    fig, axes = plt.subplots(2, 1, figsize=(7, 9), sharex=True)
    for ax, (lim, ltitle) in zip(axes, LIMITS):
        for cfg, label, color, dash in SERIES:
            pts = sorted((r['c'], fmt(r)) for r in rows if r['config'] == cfg and r['limit'] == lim)
            pts = [(c, v) for c, v in pts if v is not None]
            if not pts: continue
            xs, ys = zip(*pts)
            ax.plot(xs, ys, color=color, linestyle=dash, linewidth=2, marker='o', markersize=7,
                    markeredgecolor='white', markeredgewidth=1.5, label=label)
        ax.set_title(ltitle, loc='left', fontsize=13, color=TEXT2)
        ax.set_xscale('log'); ax.set_xticks([1, 6, 12, 24, 48]); ax.set_xticklabels(['1', '6', '12', '24', '48'])
        ax.minorticks_off(); ax.grid(axis='y', color=GRID); ax.set_axisbelow(True)
        for s in ('top', 'right'): ax.spines[s].set_visible(False)
        ax.set_ylabel(ylabel); ax.set_ylim(bottom=0, top=ymax)
        if note: ax.text(0.02, 0.95, note, transform=ax.transAxes, fontsize=11, color=TEXT2, va='top')
    axes[-1].set_xlabel('PDFs requested at the same time')
    h, l = axes[0].get_legend_handles_labels()
    fig.legend(h, l, loc='upper center', ncol=2, frameon=False, fontsize=11, bbox_to_anchor=(0.5, 0.955))
    fig.suptitle(title, x=0.04, ha='left', fontsize=16, fontweight='bold', color=TEXT, y=0.99)
    fig.tight_layout(rect=(0, 0, 1, 0.9)); fig.savefig(path, dpi=150); plt.close(fig)

def ablation_fig(rows, path):
    steps = [('g840-default', 'Gotenberg 8.40, standard'),
             ('abl-0-gotenberg-like', 'Our service, same request\nas Gotenberg (JS on)'),
             ('abl-1-js-off', '+ JavaScript off'),
             ('abl-2-load-wait', '+ wait for "load", not network idle'),
             ('abl-3-block-urls', '+ block Google Fonts, thumbnails'),
             ('abl-4-pooled-fetch', '+ shared photo downloads (= ours)'),
             ('g840-tuned', 'Gotenberg 8.40 tuned (reference)')]
    levels = [c for c in (12, 48) if any(r['config'].startswith('abl') and r['c'] == c for r in rows)]
    fig, axes = plt.subplots(len(levels), 1, figsize=(7, 3.2 * len(levels) + 0.8))
    if len(levels) == 1: axes = [axes]
    for ax, c in zip(axes, levels):
        vals = []
        for cfg, label in steps:
            r = next((r for r in rows if r['config'] == (cfg if cfg != 'abl-4-pooled-fetch' else 'ours') and r['c'] == c and r['limit'] == '4cpu'), None)
            vals.append((label, r['pdf_per_s'] if r else 0, r))
        y = range(len(vals))[::-1]
        colors = ['#f47230'] + ['#257de0'] * (len(vals) - 2) + ['#f47230']
        ax.barh(list(y), [v[1] for v in vals], color=colors, height=0.6)
        for yi, (label, v, r) in zip(y, vals):
            note = f'{v:.2f}/s' + (f'  ({r["failed"]} failed)' if r and r['failed'] else '')
            ax.text(v, yi, '  ' + note, va='center', fontsize=11, color=TEXT)
        ax.set_yticks(list(y)); ax.set_yticklabels([v[0] for v in vals], fontsize=12, color=TEXT)
        ax.set_title(f'{c} at the same time (4 CPU)', loc='left', fontsize=13, color=TEXT2)
        ax.set_xlim(0, max(v[1] for v in vals) * 1.45); ax.grid(axis='x', color=GRID); ax.set_axisbelow(True)
        for s in ('top', 'right'): ax.spines[s].set_visible(False)
        ax.set_xlabel('successful PDFs per second')
    fig.suptitle('Where the speed comes from, step by step', x=0.02, ha='left', fontsize=16, fontweight='bold', color=TEXT)
    fig.tight_layout(); fig.savefig(path, dpi=150); plt.close(fig)

if __name__ == '__main__':
    ap = argparse.ArgumentParser(); ap.add_argument('main'); ap.add_argument('ablation', nargs='?'); ap.add_argument('--out', default='charts')
    a = ap.parse_args(); os.makedirs(a.out, exist_ok=True); rows = load(a.main)
    metric_fig(rows, 'pdf_per_s', 'Speed: 2.0–2.7× tuned Gotenberg', 'finished PDFs per second',
               f'{a.out}/throughput.png', lambda r: r['pdf_per_s'])
    metric_fig(rows, 'p95_s', 'Waiting time: shortest for ours', 'seconds (95% of requests faster)',
               f'{a.out}/latency.png', lambda r: r['p95_s'])
    metric_fig(rows, 'cpu_s_per_pdf', 'CPU per PDF: 2–2.6× less than tuned',
               'CPU seconds per finished PDF', f'{a.out}/cpu.png',
               lambda r: r['cpu_s_per_pdf'] if r['ok'] and r['cpu_s_per_pdf'] <= 20 else None, ymax=16,
               note='Standard Gotenberg: 14 s for one PDF, and more when it fails')
    metric_fig(rows, 'peak_mb', 'Peak memory: 1.7× less on a 1 GB server', 'MB',
               f'{a.out}/memory.png', lambda r: r['peak_mb'])
    metric_fig(rows, 'failed', 'Failed requests: none for ours', '% of requests',
               f'{a.out}/failures.png', lambda r: round(100 * r['failed'] / r['n']), ymax=105,
               note='Our service and both tuned Gotenbergs: 0 failures')
    if a.ablation: ablation_fig(load(a.ablation) + rows, f'{a.out}/ablation.png')
