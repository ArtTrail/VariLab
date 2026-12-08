# VariLab User Guide

VariLab is a standalone desktop tool for processing stellar variability data — light
curves for variable stars, eclipsing binaries, or any target where you want a
magnitude-vs-time series rather than a transit fit. It takes a folder of
**pre-calibrated, plate-solved FITS frames** (VariLab does not do dark/bias/flat
calibration or frame registration itself — that must already be done, e.g. in NINA,
PixInsight, or FITS Calibrator) and produces a differential-photometry light curve,
a period search, and export files ready for AAVSO submission or further analysis.

**Availability**: self-contained builds for Windows, macOS (Apple Silicon and Intel),
and Linux are all available from the GitHub Releases page
(github.com/ArtTrail/VariLab/releases) — no separate .NET install needed on any
platform.

---

## Table of Contents

1. [Workflow overview](#1-workflow-overview)
2. [Data tab](#2-data-tab)
3. [Comp Stars tab — the Stone Method](#3-comp-stars-tab--the-stone-method)
   - [Pre-flight checks](#pre-flight-checks)
   - [What it queries, and why](#what-it-queries-and-why)
   - [Selection criteria](#selection-criteria)
   - [Magnitude assignment — priority chain](#magnitude-assignment--priority-chain)
   - [Controls](#controls)
   - [Field Viewer](#field-viewer)
4. [Photometry tab](#4-photometry-tab)
   - [Aperture size, Aperture Sweep and Aperture Preview](#aperture-size-aperture-sweep-and-aperture-preview)
   - [How Aperture Sweep chooses a size (Batch and Automator)](#how-aperture-sweep-chooses-a-size-batch-and-automator)
   - [Run Log and the frame table](#run-log-and-the-frame-table)
5. [Results tab](#5-results-tab)
   - [Exports](#exports-automatic)
6. [Period Analysis (Experimental)](#6-period-analysis-experimental)
   - [Comparison with published values](#comparison-with-published-values)
   - [Multi-frequency and irregular analysis](#multi-frequency-and-irregular-analysis)
   - [Blazhko check](#blazhko-check)
7. [Transforms tab — color-term calibration](#7-transforms-tab--color-term-calibration)
8. [Batch Process](#8-batch-process)
9. [Settings and Diagnostics](#9-settings-and-diagnostics)
10. [Known limitations](#10-known-limitations)

**Appendices**
- [Appendix A: Sources for AAVSO-related design decisions](#appendix-a-sources-for-aavso-related-design-decisions)
- [Appendix B: PSF photometry vs. difference imaging in crowded fields](#appendix-b-psf-photometry-vs-difference-imaging-in-crowded-fields)
- [Appendix C: From Python to C# — How VariLab Was Built](#appendix-c-from-python-to-c--how-varilab-was-built)
- [Appendix D: How VariLab Measures a Star's Brightness (Aperture, PSF Fit, and ePSF)](#appendix-d-how-varilab-measures-a-stars-brightness-aperture-psf-fit-and-epsf)
- [Appendix E: Why an Aperture curve can look cleaner than PSF Fit in a crowded field](#appendix-e-why-an-aperture-curve-can-look-cleaner-than-psf-fit-in-a-crowded-field)
- [Appendix F: Scatter, noise and amplitude — reading a light curve's quality](#appendix-f-scatter-noise-and-amplitude--reading-a-light-curves-quality)
- [References](#references)

---

## 1. Workflow overview

The first four tabs are used in order for each night's data; the last two are separate tools:

1. **Data** — point to your input folder and identify the target
2. **Comp Stars** — automatically select comparison stars (the Stone method); the Field
   Viewer shows the frames, lets you exclude bad ones, pick the target and edit comps
3. **Photometry** — extract the differential light curve across all frames (Aperture and/or
   PSF Fit)
4. **Results** — automatic export (AAVSO report, plots, Excel), a quick period search,
   color transformation and magnitude vetting
5. **Period Analysis** — find the period of a multi-night light curve loaded from saved
   exports, compare it with published values, and check for Blazhko modulation or several
   frequencies
6. **Transforms** — measure your setup's color term, used by the Results tab

**Batch Process** (many targets in one run) is a switch on the Data tab. The **Tools** menu
holds the Automator (unattended processing of a night's frames), Settings and Diagnostics
(the session log). Every section of the app has a **[?]** button with a short explanation,
and most controls have a tooltip. **Help → User Guide** shows this guide inside VariLab, and
**Help → Save User Guide as PDF** saves a PDF copy to print or share.

---

## 2. Data tab

| Field | Purpose |
|---|---|
| Target Directory | Folder of FITS frames — must be pre-calibrated and pre-plate-solved (valid WCS in each file). Frames can be plain FITS (`.fits`, `.fit`, `.fts`) or tile-compressed FITS (`.fz`, e.g. `frame.fits.fz` from fpack or an observatory archive) — VariLab reads `.fz` directly, with no need to decompress first (RICE_1 and GZIP_1 compression; HCOMPRESS_1 and PLIO_1 are not supported). All frames should be the **same filter** — VariLab does not separate frames by filter, so a folder with mixed bands would produce a meaningless mixed-band light curve; a warning banner appears when the frames' FILTER headers differ. As soon as a valid folder is set, VariLab reads the first FITS file's header for `OBJECT` and `FILTER` and auto-fills Target Name and Filter below (see next row) — then automatically runs the RA/Dec lookup. **Pointing this at a new folder clears the Comp Stars, Photometry, and Results tabs** — selected comps, the light curve, and period-search output from whatever dataset was open before are reset, so they can't be mistaken for results from the new one. Remembers its own last-used folder across sessions, independently of every other directory field in the app (Output Directory, and the Batch window's own Input/Results Directories each remember their own separately). |
| Output Directory | Where the `VariLab_Results_…` export folders (AAVSO `.txt`, plots, Excel report) are saved — see [Exports](#exports-automatic). Defaults to the folder **above** the Target Directory each time the Target Directory changes, so results sit next to the frames rather than mixed in with them. Browse to another folder to save elsewhere for the rest of the session; once you do, changing the Target Directory no longer moves it. The next session starts from the default again. |
| Batch Process | A switch above the Target section. On, Target Name/RA/Dec are replaced by a list of targets to process one after another on the same frames — see [Batch Process](#8-batch-process). |
| Target Name | The star's designation (e.g. `V0338 Cen`, `KELT-8`). Used for the AAVSO export's `#NAME` field and as the title on exported plots. Auto-filled from the FITS header's `OBJECT` keyword when a Target Directory is set — a trailing lowercase exoplanet-letter suffix is stripped (e.g. `KELT-8 b` → `KELT-8`, `TOI-4463 A b` → `TOI-4463 A`, keeping the uppercase host-star component letter). Edit it manually any time. **Trust this over the FITS header if they disagree** — see the Comp Stars tab's "Target not in frame" check below for a real case where a stale `OBJECT` header pointed VariLab at the wrong star entirely. |
| Target RA / Target Dec | The target's sky position. Accepts **decimal degrees** (`213.9153`) or **sexagesimal** (`14:15:39.7` for RA, `-47:28:46` for Dec); a decimal comma (`213,9153`) is also accepted. Auto-filled by Look Up RA/Dec. Typed coordinates are treated as a catalog position (epoch 2000). A note under the coordinates says what date the position is for. |
| **Look Up RA/Dec** button | Enter a Target Name and click this to auto-fill RA/Dec. It queries, in order: **AAVSO VSX** (variable star index) [25] → **NASA Exoplanet Archive** (host star or planet name) [6] → **SIMBAD** (general object database [7], resolves almost any common designation). The first catalog that recognizes the name wins; the status line reports which one matched and under what name. This same lookup runs automatically right after Target Name is auto-filled from a FITS header. Two extras: if VSX knows the star under the **same name spelled differently** (`V 0921 Peg`, `v921 peg`), the name is changed to VSX's spelling so the AAVSO report uses a name WebObs recognizes (a genuinely different name, such as HD 189733 for V0452 Vul, is kept for file names and plots, but the AAVSO report's NAME field uses the VSX name, because WebObs rejects a name it has no AUID for); and with frames loaded, the position is **moved to the frames' date** using the star's Gaia DR3 proper motion (HD 189733 has moved 6.7″ since 2000). Without frames, or if Gaia doesn't answer, the position stays at epoch 2000 and Comp Stars applies the correction. To set the target by clicking it on an image, use **Pick Target** in the [Field Viewer](#field-viewer) — a picked position is kept for the frames' date and never corrected twice. |
| Filter | The observation's filter band. Matters for comp-star magnitude lookups — pick the one that actually matches your images. Auto-filled from the FITS header's `FILTER` keyword when a Target Directory is set. **Required** — Comp Star Selection refuses to run without one selected (blank, or a FITS header value that doesn't match any option in the dropdown, both block with a status message telling you to pick one here first). |
| AAVSO Observer Code | Your AAVSO observer code, written into the `#OBSCODE` field of AAVSO exports. Optional but needed for a real AAVSO submission. Persists between sessions, so it doesn't need re-typing every time. |
| AAVSO GROUP | Optional, e.g. a campaign ID; written into the GROUP field of every exported AAVSO record. Persists between sessions. |

---

## 3. Comp Stars tab — the Stone Method

This is the most important step: VariLab needs a set of comparison stars with known
magnitudes to turn raw target flux into a calibrated differential magnitude. This
selection process is called the **Stone method**, named for Geoff Stone, author of
the `CompStarSelector` / `exotic-proto` project this logic was ported from [1] (native
C#, no Python/Docker dependency). The same method is already used inside TransitLab
for exoplanet transit work.

### Pre-flight checks

Before spending any time on catalog queries, Comp Star Selection checks three things
and stops with a dialog if any fails:

- **Plate solve required** — if fewer than half the frames in the Target Directory
  have a WCS solution, there's nothing for the pipeline to project comp stars onto.
  Plate-solve the dataset first (Astrometry.net is recommended for small/undersampled
  formats like MicroObservatory's [8] 650×500, where ASTAP's quad-matching is unreliable).
- **Target not in frame** — the resolved target position is checked against the
  reference frame's own plate solution. If it's more than a degree (or three
  frame-widths, whichever is larger) away from where the frame is actually centered,
  a dialog reports both positions and the separation, then stops. This catches a real
  failure mode: a FITS `OBJECT` header left over from a *different* target earlier in
  the same imaging session (the frame is correctly plate-solved and really is
  pointing somewhere else — the header is just wrong). Without this check, the
  pipeline used to run its full ~15–90s Gaia/APASS/VSP/GSPC sequence and only fail
  much later with an opaque "0 candidates in frame" — this catches it immediately and
  says why. If you hit this, check Target Name/RA/Dec on the Data tab against what
  this dataset actually is, and consider that other frames in the same folder may
  have the same stale header.
- **Target outside the image** — the target can be close enough to the frame's pointing
  to pass the check above and still fall outside the image itself (the dataset simply
  doesn't cover it). The dialog gives the target's position and the pixel it falls on,
  so you can see how far outside the frame it is.

### What it queries, and why

1. **Gaia DR3** [2] — a cone search covering the field, returning the brightest stars
   (up to 2,000) below a magnitude limit. This is the base candidate pool. A second,
   deeper search within 30″ of the target (to G 21.5) is used to identify the target
   itself, its proper motion and its close neighbors — in a crowded field such as a
   globular cluster the field search can fill up with brighter stars before reaching
   the target. The target is matched at the date its position is for (epoch 2000 for a
   catalog position), with each Gaia star moved by its own proper motion, so a
   fast-moving target isn't confused with a faint background star. The Pipeline Log
   notes when the field search hit its 2,000-star limit. The searches go to the ESA
   Gaia archive; when it is busy or down they switch at once to the copy of Gaia DR3
   at NASA/IPAC IRSA, and the Pipeline Log says so. Each field's answer is saved, so a
   rerun of the same field needs no Gaia server at all.
2. **AAVSO VSP** (Variable Star Plotter) [4] — AAVSO's own vetted comparison-star
   sequences, when one exists for the field. Always queried alongside Gaia.
3. **APASS DR9** [5] — an all-sky photometric survey (Johnson B/V, Sloan g'/r'/i'),
   used to fill in magnitudes for Gaia-only candidates. It is fetched from VizieR
   (Strasbourg); when that server doesn't answer, from the Harvard VizieR mirror instead,
   and the session log says which was used.
4. **Gaia GSPC** synthetic photometry [3] — Gaia's own synthetic magnitudes derived
   from its low-resolution spectra, generally the most precise catalog source
   available (~0.005–0.015 mag).
5. **AAVSO VSX** (Variable Star Index) [4][25] — cross-checked against every candidate to
   hard-exclude any star within 5″ of a known variable (a bad comp star is one that
   varies itself).

### Selection criteria

![Comp-star selection: catalogs, filters, scoring, image check, magnitude source](Docs/images/comp_selection_flow.png)

*The whole selection in five steps; each is described below. If a run ends with "No
candidates", the Pipeline Log shows how many stars each step kept.*

Candidates are scored and ranked on:

- **Color match** (Gaia BP−RP close to the target's) — most important when color
  match is possible, since mismatched colors introduce differential atmospheric
  extinction over the course of a night
- **Magnitude similarity** — stars brighter than the target get full credit; dimmer
  stars are penalized on a sliding scale
- **Astrometric quality** — Gaia RUWE (a well-behaved single-star solution). Gaia
  candidates must pass RUWE < 1.1; if fewer than 8 do, the limit relaxes to 1.2, then
  1.4. Gaia photometry must also be reasonably precise (flux/error > 200), and the
  star must fall within −2 to +3 mag of the target's G. AAVSO VSP stars are not held
  to the RUWE limit (they are already vetted); a high RUWE only lowers their score.
- **Isolation** — excluded if any Gaia star brighter than G 17 lies within 15″ (10″ when the
  frame's NSTARS header reports more than 500 stars), whether it is brighter or fainter than the candidate. For neighbors
  brighter than G 12 the radius grows by 30″ per magnitude, so a very bright star keeps
  comps well away. (If every candidate fails, the check is relaxed and the log says so.)
- **Centrality** in the field of view
- A **+0.10 bonus** for AAVSO VSP stars, since they're independently vetted; valid VSP
  stars also fill the comp list first, then Gaia candidates fill the remaining places
- Stars within 30″ of the target, and stars in the outer 5% of the frame, are not used

After scoring, candidates are checked for **PSF quality** directly on the image
(not just from catalog data): rejected if saturated, low SNR (<75), an outlier FWHM
vs. the field median, or an elongated PSF (blended star). Rejected candidates are
automatically replaced from the backfill pool, for up to 3 passes.

**Target neighbor pre-flight check** — comp candidates are isolation-checked (above),
but the target itself never was, since it can't be swapped out for a cleaner one the
way a bad comp candidate can. This check applies the identical isolation standard
used for comps to the target's own position: if a Gaia-cataloged neighbor falls
within that same exclusion radius, a warning appears on this tab (and in the pipeline
log) *before* Photometry spends minutes on a run likely to have amplitude/mean-mag
contamination — see Appendix B. Non-blocking; confirmed on two real cases (V1786 Cen,
V1615 Cen) that would have tripped this immediately.

### Magnitude assignment — priority chain

Each comp star's actual magnitude value comes from one of four sources, tried in
this order:

1. **VSP** — AAVSO's own vetted sequence value. Preferred first not because it's
   necessarily the most numerically precise, but because it's the *shared*
   reference every other observer submitting data for this star uses — that
   consistency matters more for the AAVSO International Database than shaving a
   few millimagnitudes.
2. **GSPC** synthetic photometry (~0.005–0.015 mag accuracy)
3. **APASS DR9** (~0.02–0.05 mag accuracy)
4. **G→V** — a hardcoded Gaia G-band → Johnson V polynomial conversion (Evans et
   al. 2018 [15]), used only as a last resort when nothing else matches. This is the one
   source that ignores your actual observation filter (it always estimates V), so
   if you're shooting in a non-V filter and a comp star falls through to this tier,
   its magnitude may not perfectly match your bandpass. The pipeline log and the
   Comp Stars grid's **Mag Src** column show the source per star so you can see when this happened.

### Controls

- **Max comp stars** (1–25, default 10) — AAVSO's own guidance suggests 12–20 when
  the field supports it; the default of 10 is reasonable for typical fields but you
  can raise it for dense fields or lower it for sparse ones.
- **Run** executes the Stone method against the first frame you **haven't excluded**
  (see [Field Viewer](#field-viewer)), used only as a reference frame — the
  photometry pass in the next tab re-projects every comp star through *each* frame's
  own WCS.
- The **Pipeline Log** panel shows the full step-by-step trace (Gaia/VSP/APASS
  query results, the target's Gaia match and proper-motion correction, each quality
  filter, the scoring table, magnitude sources, PSF pass/fail per star) — check this
  first if a run produces "No candidates" or an unexpectedly small ensemble.
- **Target** row — the target measured the same way as the comps, shown above the
  comp list in the same columns, so its color (BP−RP), brightness, RUWE, FWHM and SNR
  can be compared with the comps'. Its magnitude is a Gaia G + BP−RP estimate in the
  observed band [16] (a variable has no catalog magnitude).
- **Comp list** — every selected comp has a checkbox: uncheck it to leave that comp out
  of Photometry without removing it from the list. A red ✗ marks a candidate rejected
  during PSF validation, with the reason in the last column. The **Name** column gives
  each comp's catalog name (AAVSO AUID for VSP stars, otherwise the Gaia DR3 number).
  An animated progress bar and an elapsed-time counter appear while selection is
  running.
- A yellow **target-neighbor warning** appears when a Gaia star lies within the
  comp-isolation radius of the target (see Target neighbor pre-flight check above).

### Field Viewer

Opened from the Comp Stars tab. It shows every frame in the folder and the selected
frame with the target and comps marked.

- **Frame list** — **Scan Frames** measures each frame's sky background and flags frames
  more than the chosen σ above the median (clouds, twilight, moonlight), unreadable or
  not plate-solved. **Exclude Flagged** excludes them in one click; **Restore All**
  undoes it; each frame also has its own checkbox. Excluded frames are skipped by
  photometry, the Aperture Sweep, the field image and Comp Stars' choice of reference
  frame. The files are never moved, and exclusions are remembered per folder. If you
  exclude the frame the comps were chosen on, the viewer tells you to run Comp Stars
  again.
- **Display** — scroll to zoom; hold the right mouse button and drag to pan (a
  left-button drag also pans). **Black** and **White** are set relative to each frame's
  sky level and noise, so one setting looks the same on every frame and still adapts
  when the sky brightens; **Auto Stretch** resets them. **Play/Pause** steps through the
  frames (speed up to 5 frames per second; a large frame takes about a quarter of a
  second to load, so the real rate can be lower), with **Skip excluded frames** and a
  frame counter.
- **Markers** — yellow = target, green = comps in use, orange = comps you excluded,
  gray = candidates rejected on the image check, and, with **Show alt comps** on, dashed
  red = alternate comps: other stars in the comp search's brightness range that weren't
  used (up to 50, spread across the frame with the most usable first). Hover over any
  marker for the star's catalog name, magnitude, color, RUWE and SNR; an alternate
  comp's tooltip also says **why it wasn't used** (Gaia variable flag, known VSX variable,
  RUWE, uncertain photometry, a neighbor too close, too near the frame edge, or not
  needed). Before Comp Stars has run, a target that still has its uncorrected catalog
  position is labeled as such, since a fast-moving star can sit beside it.
- **Click to** — two toggles, both off by default so a click does nothing. **Pick
  Target**: click the target star; its centroided position is sent to the Data tab.
  **Edit Comps**: click a comp to include/exclude it, a gray rejected candidate or a
  dashed red alternate comp to add it (its catalog magnitude is filled in for you to
  confirm), or any other star to add it with a magnitude you enter.

---

## 4. Photometry tab

Runs multi-frame differential photometry using the comp ensemble from the previous
tab. **Aperture** and **PSF Fit** are independent checkboxes, not an either/or choice
— check one, or both. Checking both runs Aperture fully (including its own Results
export) and then PSF Fit fully, one after the other, rather than requiring two
separate manual Run clicks. An elapsed-time counter is shown next to the status line
while a run is in progress.

An overview of the pipeline itself:

1. **Aperture sizing** — determined once from the reference frame (Auto: aperture =
   1.7×FWHM, sky annulus 3–5×FWHM; or a Manual size, see
   [below](#aperture-size-aperture-sweep-and-aperture-preview)), then held fixed across
   every frame. A size
   that adapted per-frame would inject spurious flux changes into the light curve
   that have nothing to do with real variability. The sizing FWHM is the *median
   of the comp ensemble's* measured FWHM, not the target's own — comps are chosen
   to be isolated, clean point sources (the comp-selection step's isolation
   check), so their FWHM is a more trustworthy basis than a single measurement
   taken directly on the target. This matters because a neighbor close enough to
   blend into the target's own reference-frame measurement — without being close
   enough to trip the centroid-drift guard in step 7 — can otherwise inflate the
   target's own FWHM and, from that, oversize the aperture for the whole run,
   capturing more of the neighbor's flux every frame (confirmed on a real case:
   KELT-8, with a G=11.8 Gaia neighbor 9″ away biasing the target's own FWHM to
   11px against the comp ensemble's clean 4.6–5.5px). The target's own
   reference-frame FWHM is still measured as a fallback, used only if no comp
   star is measurable at all. Each FWHM measurement only counts flux that exceeds
   the local sky background by a noise-based threshold (2σ over a robust sky
   sigma) — at low SNR, ordinary background noise scattered across the
   measurement window would otherwise get counted as signal and inflate the
   computed FWHM, producing a badly oversized aperture.
2. **Per-frame photometry** — for every FITS file, the target and every comp star's
   sky position is re-projected through *that frame's own WCS* (not reused from the
   reference frame), then refined to the actual local intensity centroid before the
   fixed aperture is measured. This guards against plate solves that are only
   accurate to a few pixels (e.g. ASTAP on some undersampled formats) and against
   real frame-to-frame drift — without it, a small but consistent centering error
   clips real target flux every frame, with no redundancy to average it out the way
   the multi-star comp ensemble has. Each star's position is found once per frame with
   a small search box (1.5 × FWHM) and used for every aperture size, so an Aperture
   Sweep compares sizes on the same positions. The comps' centroids also measure the
   frame's plate-solve offset. If the target's own centroid jumps between it and a
   neighbor from frame to frame (centroid jitter over 1.3 px, or more than 15% of
   frames jumping over 2 px), the whole run measures the target at its plate-solve
   position corrected by that offset instead, and the sizing line on the Photometry
   tab says so.
3. **Per-comp magnitude estimate** — `target_mag = comp_mag − 2.5·log10(target_flux / comp_flux)`
   for each comp star independently.
4. **Ensemble bias correction** — different comp stars' magnitude sources (VSP vs.
   GSPC vs. APASS vs. G→V) can disagree with each other by a small, *constant*
   amount across the whole run — that's a catalog calibration difference, not
   noise. VariLab estimates each comp's own median offset from the ensemble
   consensus (over all frames) and removes it before combining, so the reported
   error reflects genuine per-frame measurement noise rather than inter-catalog
   disagreement.
5. **Weighted-median combination** — the final magnitude for each frame is the
   bias-corrected, SNR-weighted median across all comps. The uncertainty (MERR) always
   combines two parts, as AAVSO's VPhot does: how much the comps disagree with each
   other that frame (weighted MAD with 3 or more comps, weighted standard deviation with
   2, none with 1) and the target's own photon noise (1.0857 / its S/N, including sky
   and read noise): MERR = √(comp disagreement² + photon²). See Appendix A.
6. **Sigma-clipping** — outlier frames (3σ, 2 passes) are flagged rejected rather
   than deleted, so you can still see them in the frame-by-frame grid.
7. **Centroid-drift rejection** — the local-centroid refinement in step 2 is a
   flux-weighted centroid over a search window around the WCS-projected position, so
   if a much brighter star happens to fall inside that window, it can dominate the
   weighted average and pull the centroid mostly or entirely onto itself instead of
   the real target — this was confirmed in a dense cluster field, where a Gaia
   neighbor only 4.4″ away and ~2.2 mag brighter corrupted about 65% of a target's
   frames with a bogus, much-brighter reading that alternated with the real one from
   frame to frame. Any frame (or individual comp star) whose refined centroid moves
   more than 6px from its WCS-projected starting point (after also trying a larger
   search box) is now rejected rather than
   trusted — this is checked separately for the target and for each comp star, and
   also applied to the one-time reference-frame FWHM measurement that sizes the
   aperture for the whole run. This only ever matters when a bright neighbor falls
   within the centroid search radius, which in practice means dense or cluster
   fields — an isolated target's centroid should never legitimately drift anywhere
   near 6px, so this is invisible in normal use. Rejected frames show up in the
   frame-by-frame grid with reason "target centroid drifted N.Npx from WCS position".
   When a run measures the target at the comp-anchored position instead (step 2), the
   target's own centroid isn't used, so its frames are measured there rather than
   rejected for drift.
8. **Nearby-star warning** — a complementary, non-blocking check for the case a
   neighbor is close enough to blend into the target's photometry without pulling
   the centroid past the 6px threshold in step 7. If the target's own
   reference-frame FWHM (measured in step 1) is 1.5× or more the comp ensemble's
   median FWHM, VariLab shows a warning in the Photometry tab's status line (and
   logs it to the session log) naming the measured ratio, so you know to check the
   field for a close companion. It doesn't stop or alter the run — aperture sizing
   already defends against this in step 1 by using the comp median instead of the
   target's own reading — this is just a flag that contamination may still be
   present even after that defense, since a wide or partial blend can survive it.

**PSF Fit** follows the same steps from step 3 on, but measures each star by fitting a
model of the star's shape (an empirical PSF, built from bright isolated stars — once
for the whole run by default, or rebuilt every N frames if set in Settings → PSF Fit)
instead of summing an aperture, fitting
the target's close Gaia neighbors at the same time [10][17]. A per-star aperture
correction puts every star on the same scale (Appendix D). Frames where the target's
fit is unreliable — too poor a fit (qfit), signal below the S/N floor, or a fit that
drifted off the star — are rejected, with the engine's reason in the frame table. See
Appendices B, D and E for when to use it.

### Aperture size, Aperture Sweep and Aperture Preview

- **Aperture size: Auto / Manual.** Auto = 1.7 × the reference FWHM, sky annulus 3–5 ×
  FWHM (step 1 above). Manual = your multiple of the FWHM; the sky annulus follows the
  aperture at Auto's proportions unless changed under *Advanced*, but never comes closer to
  the star than Auto's 3–5 × FWHM: with a small aperture (e.g. 1 × FWHM) a following annulus
  would otherwise sit inside the star's own wings, taking some of its light as "sky". Larger
  apertures still move the annulus outward with them. Choosing Auto keeps your Manual size
  for when you switch back. The sizing a run used is written to the AAVSO NOTES and the
  Excel report. In crowded fields a smaller aperture can be better, because it takes in
  less light from neighbors.
- **Aperture Sweep** runs several sizes in one pass (each frame is read once) and
  tabulates, for each size, the target's drift over the run, its scatter and its
  point-to-point noise next to the same numbers for the comps (each comp measured
  against the others). If the comps' drift changes with size as much as the target's,
  the change is a measurement effect, not the star. The window measures the sizes in its
  **Multipliers** box (default 1.3, 1.7, 2.2, 2.7, 3.2 × FWHM) plus Auto. **Target level
  (vs 1.0×)** shows the target's median magnitude at each size and how far it is from the
  1.0 × FWHM aperture's — or, when 1.0 isn't listed, the listed size closest to it (1.3 ×
  with the default list; add 1.0 to the list to compare against 1.0 × itself). *neighbor?*
  marks a size more than 0.10 mag off (see
  [How Aperture Sweep chooses a size](#how-aperture-sweep-chooses-a-size-batch-and-automator)).
  Two charts under the table plot the drift and the scatter against aperture radius, the
  target in blue and the comps' median in orange. This window never picks a size for you. **Use Selected Size** applies the chosen row and
  closes the window; **Save CSV** writes the table.
- **Aperture Preview** draws the aperture (yellow) and the inner and outer
  edges of the annulus (blue) at true scale on the reference frame, around the target and every
  included comp. Up/down arrows set each in multiples of the reference FWHM (pixels and
  arcseconds are shown too); the aperture and annulus redraw as you click. These are the Photometry
  tab's own settings: a change switches sizing to Manual, and a size chosen in the Sweep
  appears here at once. The annulus stays at least 2 px outside the aperture and at
  least 4 px wide; moving either annulus edge turns off *Annulus follows the
  aperture*. Orange marks a cataloged Gaia star inside an aperture (down to 5 mag
  fainter, about 1% of the light) or in an annulus (down to 2 mag fainter), from the
  last Comp Stars run's star list. Under the target, its **brightness profile** (curve
  of growth) shows the fraction of its light inside each radius; where the curve
  flattens, the star's light has ended [18].
- **Sky on very short / low-gain exposures.** The sky is normally the clipped median of
  the annulus. When the reference frame's sky is quantized (one pixel value holds ≥ 10%
  of sky pixels within 1σ of the median — typical of 1–5 s gain-0 frames, where many
  pixels are exactly 0 after calibration), the whole run uses a clipped-mean sky
  instead, which removes a large faint-star bias. Normal data is unchanged; the choice
  is noted in the exports.

### How Aperture Sweep chooses a size (Batch and Automator)

When Batch Process or the Automator runs with *Aperture Sweep*, VariLab measures every listed
size, plus Auto (1.7 × FWHM) and 1.0 × FWHM, in one pass over the frames and picks one size
automatically. The default list is 0.8 to 2.7 × FWHM in steps of 0.1 (up to 25 sizes can be
listed). Because sizes are multiples of each night's FWHM, they follow the seeing, and the
broad range covers bright and faint stars, sparse and crowded fields. Twenty sizes take only
about 8% longer than five, since reading each frame is the slow part.

1. **Level guard: drop the sizes that are measuring a neighbor.** For each size, VariLab takes
   the target's median magnitude over the run and compares it with the median at **1.0 ×
   FWHM**, which is always measured. A size whose level differs by more than **0.10 mag** is
   left out. All sizes are measured on the same frames, so a level change can only come from
   what each aperture contains: on an isolated star it drifts slowly, by a few hundredths of a
   magnitude between 0.8 × and 2.7 × FWHM (M15's V0804: +0.03 at 0.8 ×, −0.09 at 2.7 ×), while
   a neighbor's light moves it by tenths of a magnitude or more. The reference is a fixed size,
   not the smallest one listed, so the guard gives the same answer whatever list you use.
2. **Of those, keep the sizes that measured nearly every frame** — at least 90% of the most
   frames any of them kept.
3. **Of the rest, use the size with the lowest point-to-point scatter in the target's light
   curve.** Point-to-point scatter compares each frame with the next, minutes later, so it
   measures noise in the aperture (sky, neighbor light, centering), not the star's
   variability, which barely changes between consecutive frames. The scatter is compared
   rounded to the nearest 0.5 mmag; sizes that round to the same value count as a tie, and a
   tie goes to the smaller aperture.

Why step 1 is needed: a larger aperture around a blended star takes in more of the brighter
neighbor. The neighbor doesn't vary, so the light curve gets *quieter* — the lowest scatter of
all — while the reading is mostly the neighbor's. Without the guard, the sweep would pick
exactly that size.

![Aperture Sweep level guard: V0953 Peg (blended) and V0804 Peg (isolated), M15, 2026-11-20](Docs/images/sweep_level_guard.png)

*M15, 2026-11-20, 81 frames, FWHM about 7 px.* **A:** the target's level at each size,
relative to 1.0 ×. V0804 (isolated, blue) stays inside the ±0.10 mag band at every size.
V0953 (blended, orange) brightens by 0.18 mag at 1.3 × and by 1.4 mag at 2.7 ×, where it
reads 14.52 against a VSX range of 15.73–16.25. **B:** point-to-point scatter at each size.
For V0953 the lowest scatter is at 2.7 × (26 mmag) — the neighbor's light — so the guard
excludes it (hollow markers) and the sweep uses 1.0 ×. For V0804 nothing is excluded and the
sweep uses 1.3 ×, its lowest scatter.

On 20 M15 targets the guard changed one choice (V0953) and left the other 19 as they were.

**What you see.** The run log line says which size was chosen and which sizes the guard left
out. The sweep CSV in the target's folder has, for every size, `target_median_mag`,
`level_vs_1.0x` and `level_guard` (`ok` or `excluded`), next to the scatter columns.

**Practical use.** Because the guard keeps the chosen size within about 0.1 mag of the
1.0 × FWHM level, running a fresh sweep every night is fine: a different size on
another night won't shift the target's level by more than that. For a blended target,
also try **PSF Fit**, which fits the target and its neighbors separately when they are at
least about one FWHM apart, and keep whichever result has the lower scatter and a level
inside the star's known range.

### Run Log and the frame table

- **Frame table** — one row per frame: file, JD, airmass, magnitude, error, SNR, comps
  used, and whether (and why) the frame was rejected. **Exclude Transit…** removes a
  time range (e.g. an exoplanet transit) from the light curve.
- **Run Log** (bottom of the tab) — every progress message of the run (each frame,
  every line the PSF Fit engine prints) and the run's notes, time-stamped and live.
  **Pop Out** opens it in its own window, so a long run can be followed from any tab.

---

## 5. Results tab

- **Crowding flags** — runs automatically alongside the period search. Every comp
  star's magnitude is correlated against per-frame FWHM (a good comp is non-variable,
  so its own magnitude *is* its residual); the target's magnitude is first detrended
  against a binned phase-fold (skipped if the period search's best power is too low to
  trust) before the same correlation is run on what's left. A star is flagged when the
  correlation is both statistically significant (p < 0.01) and reasonably strong
  (|r| ≥ 0.3) — with many frames, even a tiny correlation is "significant", so
  significance alone would flag most stars — a bold warning on this
  tab, in the AAVSO NOTES field, and as its own sheet in the Excel report (always
  present, even with zero rows, so its absence is a checked-and-clean result rather
  than ambiguous with "never checked"). See Appendix B for why this check exists and
  what it catches that a clean-looking light curve can still hide.
- **Period search** — runs automatically as soon as Photometry finishes, no button
  click needed (a "Re-run Period Search" button remains for after adjusting the
  min/max period range or fold period). Uses a native Lomb-Scargle periodogram
  (generalized/floating-mean formulation, Zechmeister & Kürster 2009 [12] — the same one
  `astropy.timeseries.LombScargle` implements by default), no Python dependency.
  The periodogram curve itself isn't shown — a single night's search is only a
  local diagnostic (short-timescale signals like pulsators or flares), since
  genuine long-period variability detection is what AAVSO's archive-scale,
  multi-observer analysis is for, not a single VariLab session. The best period and
  its power are reported in the summary line instead.
- **Phase folding** — folds the light curve at the best-fit period, or any period
  you type in manually (useful for checking aliases, e.g. half or double the
  detected period).
- Two plots: **Light Curve** and **Phase-Folded Light Curve** — rendered in a plain
  matplotlib-style look (white background, tomato error bars) matching the style of
  EXOTIC's own `Stellar_Variability.png` output. When Aperture and PSF Fit are both run
  on the same folder in one session and their median magnitudes agree within 0.1 mag, both
  Stellar Variability plots are drawn on the same axes so their scatter can be compared
  fairly. For how to judge that scatter (point-to-point scatter compared with MERR and
  with the star's amplitude), see [Appendix F](#appendix-f-scatter-noise-and-amplitude--reading-a-light-curves-quality).
- **Apply color transformation (TRANS=YES)** and **Setup** — choose the Setup (the
  telescope + camera these frames were taken with, as named on the
  [Transforms tab](#7-transforms-tab--color-term-calibration)); with only one setup in
  the library it is chosen for you, and the choice is remembered (Batch Process uses it
  too). VariLab uses the most recent library calibration with **the same filter and the
  same Setup ID** that is valid on the observation date: it adds T × (target BP−RP − mean
  comp BP−RP) to the exported magnitudes and marks the AAVSO records `TRANS=YES`, with the
  details in NOTES. If no calibration matches — another setup, another filter, or only
  calibrations made after the observation date — nothing is applied (the records stay
  `TRANS=NO`) and the line under the checkbox says why. A color term belongs to one
  setup, so VariLab never borrows another setup's.
- **Vet Magnitude** — on demand (needs the network): checks each run's median magnitude
  against AAVSO AID observations in the same band and against the target's Gaia
  magnitude transformed to that band [16] (Gaia covers bands AID has no data in; about
  ±0.05 mag). Aperture and PSF Fit runs from this session are vetted together. The
  result is stamped onto the Stellar Variability plot, added to the Excel report as an
  "AID Vetting" sheet, and written to `AID_Vetting.txt`.

### Exports (automatic)

All the files below are saved automatically the moment the period search
completes — no export button needed. Each run is saved into its own
`VariLab_Results_{Target}_{ObsDate}_{Mode}_N` subfolder of the Output
Directory from the Data tab (e.g. `VariLab_Results_V1585 Cen_20240702_
PsfFit_1`) — the target name, observing date, and photometry mode are all in
the folder name so an Aperture run and a PSF Fit run on the same target/night
are never mistaken for the same result without opening either one. The
trailing number still disambiguates repeat runs of the same target/night/mode
combination. Each filename also still carries its own `{yyyyMMdd_HHmmss_fff}`
timestamp (to the millisecond), and the Status line reports exactly where the files were saved.

**If a run fails** at any stage — Comp Stars, Photometry, or Results — instead
of a `VariLab_Results_...` folder, a `VariLab_FAILED_{Target}_{ObsDate}_
{Mode}_N` folder appears in the same place, containing a single
`failure_reason.txt` with the specific reason (e.g. no comparison stars
found, every frame rejected for centroid drift, too few accepted frames to
fold a light curve). `{Mode}` is `Aperture` or `PsfFit`, or `CompStars` / `Lookup` when
the run stopped before either method ran. This is the only record of a failed run — check here
before assuming a missing results folder means the target simply wasn't
tried yet.

- **AAVSO Extended Format (.txt)** — ready for AAVSO WebObs upload. Pipe-delimited
  (`#DELIM=|`) and ASCII-only, so commas and dashes in NOTES can't break the upload
  (older comma-delimited exports still load in Period Analysis). Uses `CNAME=ENSEMBLE`
  (AAVSO's documented convention when there's no single comp star to name) and
  `TRANS=NO`, or `TRANS=YES` when the color transformation is applied (above). The
  NOTES field lists every ensemble comp star used, the photometry method and aperture
  sizing, the gain and read noise used, any crowding flags, and automatically flags a
  meridian (pier) flip if the FITS `PIERSIDE` header changes mid-run — the
  magnitudes/errors themselves are never altered, only noted.
- **Stellar Variability (.png)** — a single magnitude-vs-JD plot in the EXOTIC
  visual style, for sharing or quick reference. Use the "View Stellar Variability
  PNG" button to open the most recently saved one in-app.
- **Excel Report (.xlsx)** — a workbook with these sheets (plus **Crowding Flags**,
  described above, and **AID Vetting** once Vet Magnitude has been run):
  - **Data** — every accepted frame's JD, magnitude, error, and airmass
  - **Comp Stars** — full detail on the selected ensemble (comp number "C1"/"C2"/...
    matching the field image and photometry labels, position, magnitude, source,
    FWHM, SNR, Gaia ID, AUID, separation, color, RUWE)
  - **Rejected Comps** — candidates that failed PSF validation, with the specific
    reason
  - **Plots** — the Light Curve and Phase-Folded chart images embedded directly in
    the workbook
- **CompDiagnostics (subfolder)** — one CSV and one quick-look PNG light curve per
  star, the target plus every comp: `JD, Mag, Weight, Airmass, Flux, PeakADU,
  Background, FWHM_X, FWHM_Y, FWHM_Mean`.
  **Important — what the `Mag` column / plot actually shows:** every file here plots
  the **target's** magnitude, *not* the brightness of the star named in the title.
  The "Target" file is the final ensemble (weighted-median) light curve; each "Cn"
  file ("…measured via comp Cn only") is that *same target* measured against that
  one comp star alone. So a "Cn" plot showing the target's pulsation shape is
  expected and correct — it does **not** mean the comp is variable. A comp's own
  brightness is essentially constant; what varies is the target in the numerator of
  the differential ratio. (The comp's own raw counts are the `Flux` column, which
  stays steady frame-to-frame and drifts only slowly with airmass/transparency.)
  The real diagnostic value is cross-checking *agreement*: if one "Cn" curve
  disagrees in shape with the others, that comp is suspect; if they all agree (the
  normal case), the ensemble is healthy.
  Mag/Weight are the same bias-corrected
  per-comp values that feed the weighted-median combination on the Photometry tab;
  Flux/PeakADU/Background are the same aperture-photometry values already computed
  for the main pipeline; FWHM_X/FWHM_Y come from an added per-frame PSF moment
  measurement, kept separate rather than averaged together since a directional PSF
  elongation (e.g. from differential chromatic refraction) would be washed out by
  an isotropic mean. All filtered to the same accepted frames as the main light
  curve, so every file lines up frame-for-frame with the rest of the export and
  with each other. Meant for diagnosing a light curve trend that doesn't have an
  obvious cause — is it isolated to one comp star, shared across the whole
  ensemble, or does it track a real PSF/seeing change over the session?
- **Field Image (.png)** — a stretched crop of the reference frame around the
  target and comp ensemble, with the target's own name labeled (not the generic
  word "Target") and every comp labeled "C1"/"C2"/... matching the Excel report
  and photometry output. In Aperture mode, the actual fixed aperture and sky
  annulus circles used for the whole run are drawn to scale around the target;
  in PSF Fit mode (which has no single fixed aperture size — each frame's fit has
  its own footprint) a small marker circle is drawn instead, purely to show where
  the target and comps are, not a real photometric footprint.

---

## 6. Period Analysis (Experimental)

A standalone tool for determining a variable star's period from a **multi-night**
light curve and phase-folding it — the kind of analysis you'd otherwise do in Peranso
or VStar, done in-app. It is deliberately **independent of the other tabs**: it
analyzes light-curve files you load *here*, not the current Photometry run (the
[Results tab](#5-results-tab) already runs a quick single-night period search on the
live run). It's marked **Experimental** while it's being exercised on real data.

**Why load files rather than use the current run:** an RR-Lyrae-range period
(≈0.2–1.0 d) cannot be found in a single night — the data must span at least ~2 cycles
of the period, i.e. several nights. So this tab builds its light curve from your saved
per-night exports rather than from one run.

- **Load Files / Load Folder** — *Load Files* multi-selects AAVSO `.txt` or Report
  `.xlsx` exports; *Load Folder* gathers every per-night AAVSO export beneath a folder.
  Loads are **cumulative** — press *Load Files* again to add more. The loaded files
  appear in a list: select one and **Remove Selected** to drop just that file, or
  **Clear Loaded** to start over. The target name and filter are read from the files
  themselves (the AAVSO `NAME` / `FILT` columns); loading files for more than one target
  warns you. Loading, removing or clearing files clears every result on the tab (period,
  plots, VSX comparison, Blazhko, multi-frequency, type suggestion), since they no longer
  match the data.
- **Add AAVSO Data** — adds other observers' photometry of the star from the AAVSO
  International Database, so the period is measured over years instead of a handful of
  your own nights. Set **Star** (its VSX name; filled in from your loaded files), **Band**
  (filled in from your files, usually V) and **Years back**, then click **Add AAVSO Data**.
  You can also type a star name with nothing loaded and analyze AAVSO data alone.
  - Only CCD, DSLR and photoelectric observations in that band are used. Visual
    estimates, "fainter than" limits and observations AAVSO flags as discrepant are left
    out, and so are observers with fewer than 10 points.
  - **Skip my observations** (on by default) leaves out data under your AAVSO observer
    code from the Data tab, so nights you already loaded from your own files aren't
    counted twice.
  - Each observer becomes **one file** in the list, so you can drop an observer whose data
    look wrong with Remove Selected. The file name gives the band, the observer code and
    the dates observed (UTC), e.g. `RR Lyr_V_AID_SKUB_2026-01-31_to_2026-08-16_aavso.txt`;
    a comment line inside the file adds the JD range and the number of points and nights. **Align night-to-night zero points** is turned on
    automatically once more than one file is loaded, because each observer's calibration differs by a few hundredths of a
    magnitude or more.
  - The status line says how many points and observers were added and how many were left
    out and why. When nothing can be added (no AAVSO data for the star, none in that band,
    or the download failed), a popup says so. If the band has nothing, it lists the bands
    AAVSO does have (for example,
    many faint cluster variables have only unfiltered CV data, which shouldn't be mixed
    with V).
  - The downloaded files are kept under `%AppData%\VariLab\AAVSO Data`. **Delete AAVSO**
    deletes all of them: they are taken out of the list and deleted from disk, including
    downloads from earlier sessions (they can be downloaded again any time). Your own
    files are never deleted and stay in the list. To drop just one observer, select it and
    use **Remove Selected**, which takes a file out of the list without deleting it.
  - Example: RR Lyr, V, 2 years back: 6,422 points from 6 observers; the adopted period
    0.566783 d agrees with VSX's 0.566775 d to 15 parts per million.
- **Preset + Target type** — pick a **Preset** to set the search range for a variable
  class (RR Lyrae 0.2–1.2 d, δ Scuti / short-period 0.02–0.3 d, Cepheid 1–100 d,
  Eclipsing binary 0.1–100 d, Long-period 10–1000 d, or **Custom** to set Min/Max
  yourself). The **Target type** controls how a 2× period-doubling alias is resolved:
  **Pulsator** adopts the shorter *fundamental* (the RR Lyrae behavior); **Eclipsing
  binary** adopts the longer *orbital* period (an EB has two minima per cycle, so period
  finders tend to lock onto half the orbital period); **Other / unknown** makes no
  fundamental/orbital adjustment.
- **Methods** — the period is found by three independent methods and adopted by
  **consensus**: multi-harmonic Analysis of Variance (AoV, primary —
  Schwarzenberg-Czerny 1989/1996 [13]), Phase Dispersion Minimization (PDM — Stellingwerf
  1978 [14]), and a multi-term Lomb-Scargle [26][27][28]. Agreement across all three → **HIGH**
  confidence; two agree → **MED**. Per-point errors are floored at the target median so
  a few tiny-error points can't dominate the weighted search.
- **Significance** — a **false-alarm probability (FAP)** is reported for the strongest
  peak: the AoV statistic follows an F-distribution under a white-noise null
  (Schwarzenberg-Czerny 1996 [13]), with a penalty for the number of independent
  frequencies searched (VanderPlas 2018 [28]). It leads the read-out and turns red when the peak is **NOT
  significant** (FAP above 1%), so a non-periodic, too-sparse, or too-weak dataset is
  flagged rather than handed a spurious period.
- **Results** — a weighted Fourier model gives the amplitude, mean magnitude, epoch of
  maximum light, and the Fourier parameters (R21/R31/φ21/φ31). The tab shows the three
  periodograms (each with its method's peak marked), the phase-folded light curve with
  the Fourier model overlaid, and — beside it — the curve folded at **2×P** so you can
  confirm single- vs double-cycle structure by eye. **Hover over a point** on either fold
  to see its phase, magnitude, date and time (UTC) and where it came from: the AAVSO
  observer code for Add AAVSO Data points, otherwise the file name. That way an outlying
  observer or night can be found and removed from the list. If the loaded baseline is too short
  to span ~2 cycles of the shortest period searched, the run is **refused** with a clear
  message instead of returning a spurious period.
- **Band and alignment** — when the files contain more than one filter, a **Band**
  selector analyzes one band at a time (amplitudes and mean magnitudes differ between
  bands). **Align night-to-night zero points** fits one constant offset per night/file
  together with the light-curve model and removes it before the final search — useful
  when nights were calibrated slightly differently (different comps, Aperture vs PSF).
  The checkbox sits just below Preset and is **on by default**. It also removes any real
  night-to-night change in mean brightness, so run both ways and trust what appears in both; Check Blazhko always
  does this itself, whichever way the checkbox is set. Aligned magnitudes are for
  analysis only, not for AAVSO reports.
- **Sampling-alias warnings** — the result says whether the period could be confused
  with a sampling cycle (1 sidereal day, 1 synodic month, 1 year); a sampling-window
  value near 1 means every observation fell at the same phase of that cycle.
- **Type suggestion** — a rule-based guess at the variable type from the period,
  amplitude and light-curve shape (rise time, harmonic ratios, eclipse-like flat maxima
  or unequal minima), using published Fourier-parameter criteria [31][32][33][34][35].
  The suggested Preset and Target type are shown under the Preset / Target type row, and
  **Apply Suggestion** (next to Target type) sets them and re-runs the analysis. It is
  enabled only when the suggestion differs from your settings, and nothing changes unless
  you click it. If the light curve repeats twice per period with fast-rising halves (a
  pulsator found at twice its period, e.g. an RR Lyrae analyzed with the Cepheid preset,
  whose 1-day Min period is above the true period), the suggestion is the pulsator at half
  the period, with the preset that covers it. A suggestion can only be as good as the
  period it is based on: with a Preset whose range misses the star's true period, the
  period found — and so the suggestion — can be wrong. The suggestion is a starting point,
  not a classification to report without checking.
- **Scope** — the period search fits one period and one Fourier model; it is optimized
  for RR Lyrae and also suits other pulsators and eclipsing binaries via the Preset /
  Target-type controls. Stars with several frequencies, Blazhko modulation, or no period
  are handled by the tools below.
- **Save Results** — opens a folder picker, creates a new subfolder in it for this save
  (`<target>_PeriodAnalysis_<date>_<time>`), then writes into it a text summary (everything run
  so far: the period result, type suggestion, VSX comparison, Blazhko check,
  multi-frequency table and irregular analysis), a periodogram PNG (the three stacked
  panels) and a folded PNG (phase-folded + model overlay alongside the 2×P alias
  check), plus a frequency CSV when multi-frequency analysis found any. Every result is
  also written to the session log (Tools → Diagnostics) as it finishes, whether or not
  you save. Save Results is disabled while an analysis is running (Analyze Period, Find
  Frequencies, Check Blazhko or a batch); so are Load Files, Load Folder, Remove Selected,
  Clear Loaded and Add AAVSO Data.
- **Batch Mode** (in the Data source row, after Load Folder) — analyzes many targets in one go. Pick a **parent folder**, then the
  folder to save the results into.
  - Each **subfolder** of the parent folder is one target: all the AAVSO exports anywhere
    beneath it are analyzed together. AAVSO exports lying directly in the parent folder are
    grouped by target name.
  - A data set is analyzed only if **every file names the same target** (the `NAME`
    column). One with more than one target is skipped, and the summary lists its files and
    the targets found in each.
  - Each data set starts from an empty list, exactly as **Clear Loaded**, is analyzed with
    the tab's current settings (Preset, Target type, Min/Max period, Align night-to-night
    zero points) and is saved as **Save Results** would, in its own subfolder of the output
    folder. When a data set has more than one band, the band with the most points is
    analyzed.
  - **Batch Mode does not add AAVSO data.** It analyzes only the files in the folders.
    To include other observers' photometry from the AAVSO database, analyze that target
    manually: load its files, then use **Add AAVSO Data**.
  - The status line shows which data set is running; **Cancel Batch** (or Cancel) stops the
    batch, and data sets already finished stay saved.
  - At the end a short popup gives the counts (done, skipped, failed, not run) with an
    **Open Summary** button. The summary lists every data set with its adopted period or
    the reason it wasn't analyzed, and is saved in the output folder as
    `PeriodAnalysis_Batch_<date>_<time>.txt`.

### Comparison with published values

After each analysis the target is looked up by name in the AAVSO Variable Star Index
(VSX) [25], which incorporates the GCVS and the large survey catalogs, and compared on:

- **Period** — the difference in days, in parts per million and in units of our own
  uncertainty (σ); within 3σ counts as agreement. A ratio of 2 or ½ is flagged as an
  alias (common for eclipsing binaries).
- **Amplitude and brightness range** — only meaningful in the same band (VSX states the
  band of its range). A brighter minimum together with a smaller amplitude than VSX
  often means light from a nearby star is mixed in (blending), especially in crowded
  fields.
- **Timing of maximum light (O−C)** — VSX's ephemeris (epoch + whole cycles × period)
  predicts when maximum should occur; O−C is our maximum minus that prediction, also
  given in phase. The comparison notes when VSX marks its epoch as uncertain, and how
  much of the O−C the period difference alone accounts for over many cycles. For
  eclipsing binaries VSX's epoch is a minimum, so expect about ±0.5 in phase.
- **Type** — VariLab's suggestion next to the VSX type.

VSX is a compilation, so its period can come from any survey; a small difference does
not automatically mean either value is wrong. **Open in VSX** shows the star's page and
the sources. Use the VSX spelling of the name in the files so the lookup finds the star.

### Multi-frequency and irregular analysis

- **Multi-frequency analysis** (δ Scuti, γ Doradus, double-mode RR Lyrae) by iterative
  prewhitening [21][23], in the standard order:
  1. **f1**, the Period Analysis result, fitted together with **all its significant
     harmonics** (2f1, 3f1, …, each kept while significant by a nested F-test). This
     includes harmonics above the search range: left out, their 1-day aliases (e.g. 3f1 −
     1 c/d) appear inside the range and look like new frequencies.
  2. Then the strongest remaining peak, fitted together with everything found so far,
     removed, and repeated until the next peak fails the false-alarm test (≤ 1%) [13][28]
     or its amplitude S/N falls below the minimum (4 by default) [24]. After each new
     frequency, all frequencies are refined again ("improve all"), with f1's harmonics kept
     locked to f1.
  3. Peaks at periods longer than the search range (≥ 4 d) are **slow changes**: night-to-
     night zero-point drifts or mean-brightness modulation. They are fitted and listed but
     not counted toward Max frequencies. If they are large, try Align nights.

  Frequencies closer than 1.5/T (T = data span) are not resolved [36]. Every row is
  labeled: main frequency, harmonic, combination (f1+f2, …), nightly systematic (≈ 1 c/d),
  daily alias, or **side peak** (within 0.25 c/d of f1 or a harmonic, i.e. a modulation
  period of 4 d or more: possible Blazhko or other modulation, not a separate mode). The
  table can be saved as a CSV. A single-mode star correctly comes out as f1 and its
  harmonics, with no other independent frequency.

  The search takes the strongest remaining peak each time and stops at the first one that
  isn't significant, so it can stop before reaching a weaker Blazhko side peak that Check
  Blazhko (which looks directly beside f1) does find. When Check Blazhko has found
  modulation, the Find Frequencies summary says so instead of calling the star simply
  monoperiodic.

  **Runs automatically.** After every Analyze Period that finds a significant period, the
  frequency search runs on its own (inside the same timer and Cancel), and the Blazhko
  check follows when the type suggestion is an RR Lyrae star (RRab or RRc) — the only
  stars the Blazhko effect applies to. **Re-run** (next to Max frequencies / Min S/N)
  repeats the frequency search after you change those two settings; **Run Blazhko Check**
  runs the Blazhko check for any other star, or again. Neither runs in Irregular /
  aperiodic mode or when no period is significant.
- **Irregular / aperiodic analysis** — chosen as a Target type, or run automatically
  when no period is significant: a χ² variability test and the intrinsic scatter beyond
  the measurement errors, the von Neumann ratio (smooth vs random changes) [29][30], the
  noise-corrected structure function [37] and the discrete autocorrelation function for
  unevenly spaced data [38] with the characteristic timescale, and runs of points well
  above (outburst) or below (fade) the typical level.

> **Note:** the engine behind this tab is the same validated numeric core used for the
> NGC 5139 RR Lyrae program (71/71 adopted periods matched the Python reference
> implementation). The multi-term Lomb-Scargle here uses the exact (`chi2`) least-squares
> method rather than astropy's default `fastchi2` FFT approximation, which can report
> power > 1 on sparse data.

---

### Blazhko check

A Blazhko star's pulsation slowly changes in size and timing over days to months. In the
frequency spectrum this shows as small, equally spaced side peaks at k·f0 ± f_B around the
main frequency f0 and its harmonics, where f_B = 1 / Blazhko period [20][21][22][23].

**Published method (what the check is built on):**
1. Fit the pulsation with as many harmonics as are significant and subtract it
   (prewhitening) [21][23].
2. Look in what is left for side peaks at k·f0 ± f_B: equally spaced triplets are the
   Blazhko signature; a single side peak (a doublet) is also common in Blazhko stars but
   can instead be a separate, non-radial frequency [20][22][23].
3. Count a side peak only if its amplitude is at least 4× the local noise (S/N ≥ 4), the
   standard significance threshold for frequency analysis, about 99.9% confidence [24].
4. Report the Blazhko period, the side-peak amplitudes and their asymmetry
   Q = (A₊ − A₋)/(A₊ + A₋) [22], and how the pulsation amplitude and phase change over
   the Blazhko cycle [21].

**VariLab safeguards (added for sparse, single-site data; not part of a published recipe):**
- **Slow drifts removed first.** Slow brightness changes, including night-to-night
  calibration offsets, have daily aliases that fall right beside f0 in single-site data,
  so they are fitted and removed before the side-peak search.
- **Harmonics combined.** Blazhko periods from 4 days to about two-thirds of the data span
  are searched, and the leftover signal at the side-peak positions of the first three
  harmonics is added up, so a modulation too weak to see at one harmonic can still show.
  The best candidate must also pass a general-purpose F-test: false-alarm probability
  ≤ 1%, corrected for the number of periods tried.
- **Must agree with and without alignment.** Night-to-night calibration differences can
  imitate side peaks, so a detection is called robust only when the same Blazhko period
  appears both with and without per-night zero-point alignment.

**Cautions:**
- Treat a Blazhko period near the 4-day lower limit, or a peak on only one side,
  carefully: nightly sampling can imitate both.
- A few bad nights (clouds, a poor PSF fit) can drive the result. If the Blazhko period
  changes when such a night is left out, the detection is not reliable.
- The S/N ≥ 4 threshold is less dependable on small data sets and at low frequencies [24].

**What the check reports:**
- **Side peaks by harmonic** — amplitude and S/N at k·f0 − f_B and k·f0 + f_B for f0, 2f0
  and 3f0, and how many harmonics show a full triplet (both sides at S/N ≥ 4). The same
  side appearing at several harmonics strengthens a detection.
- **Per Blazhko phase** — the data are split into Blazhko-phase groups and the pulsation is
  fitted in each: amplitude, phase shift, magnitude at maximum, and the light-curve shape
  parameters R21 and φ31. Plotted against Blazhko phase, with the light curve of every group
  overlaid in one chart (pulsation phase 0 = maximum light of the mean curve). In a Blazhko
  star, maximum light brightens and fades and the rise steepens and flattens through the
  cycle; curves that all lie on top of each other make the detection doubtful.
- **Blazhko ephemeris** — a time of largest pulsation amplitude plus P_B × E, from a
  sinusoid fitted to the group amplitudes (approximate when there are few groups).
- **Times of maximum light (O−C)** — every cycle whose maximum the data cover (points on
  both sides of the peak, 7+ within ±0.06 P) is timed with a parabola fit, and compared
  with the Period Analysis ephemeris. When a robust Blazhko detection was made (found both
  with and without zero-point alignment), O−C and the
  magnitude at maximum are plotted against Blazhko phase: a wave in both is the Blazhko
  signature, found independently of the frequency method. Otherwise they are plotted
  against time, where a curve means a slow period change.

![How to read O−C plotted against time: flat, sloped and curved patterns](Docs/images/oc_patterns.png)

*Reading O−C against time (schematic). **A:** scattered around zero — the period is right.
**B:** a straight slope — the period is slightly off; the slope's direction says whether it
is too short (points rise) or too long (points fall). **C:** a curve — the period itself is
changing. A Blazhko star plotted against Blazhko phase shows a wave instead.*

**Save Results** writes these plots as PNG files and the data behind them (side peaks,
per-phase values, the per-phase light curves, the timed maxima, the residual spectrum) as
CSV files, together with the multi-frequency spectra.

## 7. Transforms tab — color-term calibration

Your filter and camera don't match the standard photometric passbands exactly, so a
star's measured magnitude depends slightly on its color. The **color term** T corrects
that; applying it is called transforming the data, and AAVSO prefers transformed
observations [40][42].

- **Calibration frames** — **Load Files** (pick individual frames, e.g. a few from a large
  batch), **Load Folder** (every non-excluded FITS in a folder) and **Use Data Tab Folder**
  add to one list; **Remove Selected** and **Clear** trim it. The line under the list shows
  how many frames are loaded and their FILTER headers, with a warning if more than one
  filter is loaded. Load Files and Load Folder each open where they were last used.
- **Generate** — measure T once per telescope + camera + filter, from frames of a
  star-rich field. VariLab measures many stars on several frames spread through the set,
  takes their standard magnitudes from Gaia DR3 synthetic photometry [3] and colors from
  Gaia BP−RP [2], and fits the standard transformation equation [39]

  standard − instrumental = ZP + T × (BP−RP)

  with 3σ clipping, and a bootstrap uncertainty for T [41]. Stars whose Gaia BP−RP color is
  contaminated by a neighbor are left out, using Gaia's BP/RP flux-excess test (corrected
  excess C* more than 3σ from zero) [16]. Warnings appear for too few stars or too narrow
  a color range. Supported filters: B, V, R/Rc, I/Ic, Sloan g, r, i, z
  (SG, SR, SI, SZ), and **CV** — a clear (unfiltered) setup reduced to V, calibrated
  against Gaia V. A clear passband has a much larger color term than a V filter, so the
  correction matters more there, and the Linearity check below should be watched closely.

  Only one filter is needed because the colors come from the catalog, not from a second
  filter. Large single-filter surveys calibrate the same way: the Palomar Transient Factory
  fits a zero point plus a color term times each star's SDSS catalog color, and notes
  that its single-filter magnitudes are converted to other systems "given the objects'
  color" [43]; the Zwicky Transient Facility fits a zero point plus a color term times the
  Pan-STARRS1 catalog color for every image [44]. The limit is the same as theirs: the
  target's color is its catalog (mean) color, so a star whose color changes through
  its cycle (an RR Lyrae changes by a few tenths in BP−RP) is corrected for its average
  color. The remaining error is about T × the color change — typically 0.01–0.03 mag.
  AAVSO's own transformation guidance [40] uses two or more filters, so the NOTES of a
  transformed record state that the color is Gaia's catalog color.
- **Where to calibrate** — the tab lists suggested fields with J2000 coordinates, best
  evening months and tips: NGC 188 (00 47 11.5 +85 14 38), Landolt SA 92, 95, 98, 101, 104,
  107, 110 and 113 (centers of Landolt's standard stars) [45], M67 (08 51 23.0 +11 48 50)
  [47] and NGC 7790 (23 58 27.1 +61 12 36); NGC 188 and NGC 7790 are also Stetson
  standard fields [46]. These papers are why the fields are good choices; the standard
  magnitudes VariLab uses still come from Gaia DR3 synthetic photometry. Any field works if it has 50+ unsaturated, well-separated
  stars at G ≈ 10–16 spanning BP−RP ≈ 0.3–2.0 and passes the checks below.
- **Validation checks** — the surveys show that the method works for their instruments;
  these three checks, run with every Generate, show whether it works for yours:
  - *Linearity* — fits a curve as well as a straight line. If the stars bend away from the
    line by more than 0.02 mag across the color range, one color term fits only roughly
    and comps close in color to the target matter more. The median leftover in four
    color groups shows where it bends.
  - *Check stars* — the stars are split into five groups; T is fitted on four and tested on
    the fifth, which it never saw, for each group in turn (cross-validation). It passes
    when the color term brings these check stars closer to their Gaia standard magnitudes
    than a zero point alone, i.e. the correction is real and not fitted noise.
  - *Repeatability* — compares T with earlier library calibrations of the same Setup ID and
    filter. Measure T on 3–5 different nights or fields; they should agree within 2σ. A
    larger difference points to a bad night (focus, cloud, wrong filter) or a changed setup.

  ✓ = passed, ⚠ = problem, – = not tested yet. The results are saved with the calibration
  (the `checks` field of the calibration file) and written to the session log.
- **Library** — **Add to Library** keeps the calibration. Give each telescope + camera its
  own **Setup ID** and use it every time: the Results tab's *Apply color transformation*
  uses only a calibration whose Setup ID matches the Setup chosen there and whose filter
  matches the run, the most recent one valid on the observation date, and applies nothing
  otherwise. It adds Δ = T × (target BP−RP − mean comp BP−RP) to the exported
  magnitudes — the ensemble form of the correction [42] — and marks the AAVSO records
  `TRANS=YES`, with the details in NOTES.
- **Calibration files** — **Save Calibration File** / **Import Calibration File** share a
  calibration between computers or observers (JSON: observer code, setup ID, filter,
  T ± error, color index and reference band, date, number of stars, color range, method,
  VariLab version). **Remove Selected** deletes an old one from the library.

---

## 8. Batch Process

Batch Process runs the same Comp Stars → Photometry → Results pipeline as the main tabs for
a list of targets on the same frames (e.g. every RR Lyrae star in a cluster field). Each
target is either **Auto** (looked up, comps selected and measured automatically) or
**Manual** (its comps and photometry set up by hand on the normal tabs first).

**1. Data tab.** Switch on **Batch Process** (above the Target section). Target Name, RA and
Dec are replaced by a target list: type one name per line, as it would be typed into Target
Name, or **Import from File** (a CSV or XLSX: pick the file, then the column with the names,
then **Use column**). Every target uses this tab's **Target Directory** (the frames),
**Output Directory** (each target gets its own subfolder there), **Filter** and **AAVSO
Observer Code**. Click **Setup Batch**.

**2. Batch window.** One row per target, with:
- **Include** — untick a target to leave it out (e.g. it looked unusable in the viewers);
  Start skips it and it doesn't need setting up.
- **Mode** — Auto or Manual, set for each target.
- **Comps / Photometry** — ticks showing that a Manual target's comps and photometry settings
  are saved. Unticking one clears that saved setup.
- **State** — what a Manual target still needs; **Run** — progress during the batch.

**3. Configuring a Manual target.** Select it and click **Configure Target**. VariLab
switches to the Comp Stars tab, looks the target up and selects its comps (or puts back the
ones you saved before). A strip at the top of the Comp Stars and Photometry tabs reads
*"Configuring <target> (n of N) for the batch"*.
- Edit the comps as usual (Field Viewer: include, exclude, add a star), then **Save Comps to
  Batch**. Everything on the tab is saved: the comps, which are ticked, your additions, and
  the target's position.
- On the Photometry tab choose Aperture / PSF Fit and the aperture size (Aperture Preview,
  Aperture Sweep — apply the size you like), then **Save Photometry to Batch**. Running the
  photometry there first is optional.
- Saving the comps switches to the Photometry tab; saving the photometry highlights the next
  target that still needs setting up and brings the Batch window forward. During the lookup
  right after Configure Target, the Comp Stars Run button is disabled (selection starts by
  itself).

**4. Start** is enabled once every Manual target has both ticks; the line under it says what is
still missing. Auto targets use the **Auto targets** options: Aperture / PSF Fit, Max comp
stars, and the **aperture** — *Auto* (1.7 × FWHM), *Fixed* (your multiple of FWHM), or
*Aperture Sweep*: each listed size (plus Auto) is measured on the frames and the one with the
**lowest point-to-point scatter in the target's light curve** is used, among the sizes that keep
nearly all frames and whose level is within 0.10 mag of the 1.0 × FWHM level (the level
guard, which keeps a neighbor's light from being chosen — see
[How Aperture Sweep chooses a size](#how-aperture-sweep-chooses-a-size-batch-and-automator)).
The sweep table is saved as a CSV in the target's folder. *Aperture Sweep* of 0.8 to 2.7 × FWHM in
0.1 steps is the default (1.0 × and Auto are always measured); the aperture choice and sizes
are remembered between sessions. Manual targets use exactly what was
saved for them — no new comp selection. **Pop up the results plot** opens a preview of each
plot as it's produced.

**Save Batch / Open Batch** keep the whole setup (targets, modes, included or not, saved comps
and settings, and one merged Gaia field catalog for the neighbor check) in a file, named after
the frames' OBJECT and observation date (e.g. `M15_2026-11-20_VariLab_batch.json`). Opening one keeps the Data tab's current frames folder, so the same configured targets
can be run on another night's frames: open the batch, point the Data tab at the new folder,
Start.

If a target's name can't be resolved, if Comp Stars finds no usable comparison stars, or if a
photometry run accepts too few frames, that target is skipped and the batch moves on; the
reason is written to `VariLab_FAILED_{Target}_{Date}_{Mode}_N\failure_reason.txt` in that
target's subfolder. A source (VSP/Gaia/APASS) that fails to respond doesn't stop the batch:
whichever sources did respond are used.

### Automator (Tools menu)

For unattended nights: VariLab watches the folder your capture / calibration software writes
**calibrated, plate-solved** frames to (VariLab can't calibrate or plate-solve), and at the set
time processes them — the target from the frames' **OBJECT** header (it must be a name VSX,
the NASA Exoplanet Archive or SIMBAD knows), the filter from **FILTER** — through the same
comps → photometry → Results pipeline, as an Auto target.

- **Monitor folder** and **Process at (HH:MM)** — blank processes as soon as it's armed. While
  armed, a countdown and the number of frames arrived so far are shown.
- **Photometry** — Aperture and/or PSF Fit. **Aperture size** — Auto (1.7 × FWHM), Fixed (your
  multiple of FWHM) or Aperture Sweep (each listed size plus Auto measured; the one with the
  lowest point-to-point scatter in the target's light curve is used, after the level guard —
  see [How Aperture Sweep chooses a size](#how-aperture-sweep-chooses-a-size-batch-and-automator)).
  Aperture Sweep of 0.8 to 2.7 × FWHM in 0.1 steps is the default; your last settings are
  remembered.
- **Pop up the result plots** when done.
- **Arm / Disarm.** At the time, it waits until the newest frame is at least a minute old (a frame
  still being written isn't read; at most 5 minutes), then runs. Results go to a folder named
  after the target in the **Output folder** (Browse; blank = the monitored folder's parent
  folder); the window shows whether results
  were produced. The Automator keeps running while armed even if its window is closed — but
  VariLab itself must stay open. Its settings are remembered.

Targets are processed **strictly one at a time** — there's no option yet to
run several in parallel. The per-frame PSF Fit computation itself isn't any
faster than running it manually; what Batch Process removes is the time spent
between steps (switching tabs, waiting, re-entering the next target by hand).

---

## 9. Settings and Diagnostics

**Tools → Settings**
- **Sensor/Detector** — gain (e⁻/ADU) and read noise (e⁻) feed the uncertainty model;
  they change the error bars only, never the measured magnitudes (gain cancels in the
  differential flux ratio). Each can come from the FITS header (EGAIN/GAIN when it is a
  valid 0.1–10 e⁻/ADU value; RDNOISE/READNOIS) or be entered manually — use Manual when
  your camera writes GAIN as a gain *setting* (e.g. 56) rather than e⁻/ADU. Profiles can
  be saved and activated.
- **PSF Fit** — how often the star-shape model (ePSF) is rebuilt during a run. The default,
  0, builds one model from the reference frame for the whole run. A value like 40–50
  rebuilds it every that many frames, so it follows changes in seeing and focus through
  the night, at the cost of a little extra processing time.
- **Performance** — how many frames Aperture and PSF Fit process at once (up to this
  computer's core count). More is faster on many-core machines with fast disks; test on
  your own computer.
- **Show a settings summary before each run** — shows which gain and read noise a run
  will use and flags problems (e.g. an invalid header GAIN). The values used are always
  recorded in the exports.

**Tools → Diagnostics** shows the session log live: catalog queries, comp selection,
photometry, PSF engine output and Period Analysis results. **Save Log** writes it to a
file (useful with Help → Submit Feedback); earlier sessions' logs can be opened too.

---

## 10. Known limitations

- No per-filter frame separation in Photometry — point the Target Directory at a
  single-filter folder (a warning appears when filters are mixed). Period Analysis can
  analyze one band at a time from loaded files.
- No calibration or frame-registration pipeline — frames must already be
  calibrated and plate-solved.
- Color transformation corrects only the color term of one filter at a time (from
  Gaia BP−RP); it does not solve multi-filter transformations (e.g. B and V together),
  extinction coefficients, or all-sky photometry.
- No variable-star sequence generator (for fields with no existing AAVSO chart).
- Batch Process (see [above](#8-batch-process)) runs multiple targets
  sequentially, but not concurrently. The Automator waits for a night's frames and
  processes them all at a set time; there's no live mode that measures each frame as
  it arrives.
- The Results tab's single-night period search reports only the best period and its
  power, with no uncertainty — use Period Analysis (multi-night, with uncertainties and
  significance) for a period you intend to report.
- No difference-image analysis (DIA): for a target with a very close, bright neighbor,
  neither Aperture nor PSF Fit can be fully trusted for amplitude and mean magnitude —
  see Appendix B.

---

## Appendix A: Sources for AAVSO-related design decisions

Several of VariLab's design choices are based on AAVSO's own published guidance rather
than assumption. This appendix lists the specific claim and the source it came from, so
any decision here can be independently checked rather than taken on faith.

| Decision / claim | Source |
|---|---|
| Magnitude priority chain (VSP → GSPC → APASS → G→V): "Always use the VSP values for comparison stars unless you have experience... and good familiarity with the available photometric catalogs." | [AAVSO Guide to CCD/CMOS Photometry](https://www.aavso.org/ccd-camera-photometry-guide) |
| Ensemble size guidance (12–20 comps typical; Kent Honeycutt uses every star in frame if properly weighted) — informs VariLab's 1–25 range, default 10 | [AAVSO Guide to CCD/CMOS Photometry](https://www.aavso.org/ccd-camera-photometry-guide) |
| G→V polynomial conversion (last-resort magnitude source, used only when no VSP/GSPC/APASS value exists) | Evans, D. W., et al. 2018, "Gaia Data Release 2: Photometric content and validation," *A&A* 616, A4 — [full text](https://www.aanda.org/articles/aa/full_html/2018/08/aa32756-18/aa32756-18.html) / [arXiv:1804.09368](https://arxiv.org/abs/1804.09368) |
| `CNAME=ENSEMBLE`, `CMAG=na` is AAVSO's documented, permitted convention for ensemble photometry | [Comparison star and check star labels when submitting observations](https://www.aavso.org/comparison-star-and-check-star-labels-when-submitting-observations), [Transforming Ensembles](https://www.aavso.org/transforming-ensembles) |
| Ensemble submissions should list which comp stars were used (AUID or chart label) in the NOTES field, since the Extended Format record itself carries no per-comp detail | [Comparison star and check star labels when submitting observations](https://www.aavso.org/comparison-star-and-check-star-labels-when-submitting-observations) |
| NOTES field supports several thousand characters — no truncation risk from listing a full comp ensemble | [AAVSO Extended File Format](https://www.aavso.org/aavso-extended-file-format) |
| Non-VSP comp stars (APASS, Gaia, VizieR/ATLAS refcat2) are an AAVSO-endorsed alternative when no official VSP sequence exists for a field, not a workaround | [What to do if no AAVSO Comp Stars](https://www.aavso.org/what-do-if-no-aavso-comp-stars) |
| `TRANS=NO` (untransformed) is standard, accepted practice for this citizen-science exoplanet-host workflow — confirmed directly against a real EXOTIC 4.3.1 AAVSO submission file (NASA/JPL Exoplanet Watch's own pipeline), which also submits `TRANS=NO`. AAVSO nevertheless prefers transformed data where possible, which is why VariLab 1.6.0 added the Transforms tab and `TRANS=YES` exports | User-provided file: `AID_AAVSO_Qatar-1_20-JUN-2026.txt`. [Use of transformation coefficients](https://www.aavso.org/use-transformation-coefficients), [Transforming Ensembles](https://www.aavso.org/transforming-ensembles) |
| AAVSO's own period-analysis tool (VStar) is built around DCDFT, not literally "Lomb-Scargle" by name — but DCDFT and the Generalized/floating-mean Lomb-Scargle periodogram (what VariLab implements) are mathematically equivalent least-squares sinusoid+constant fits | [Time Series Tutorial](https://www.aavso.org/time-series-tutorial), Benn, D., 2012, "Algorithms + Observations = VStar," *JAAVSO* 40, [852](https://www.aavso.org/sites/default/files/jaavso/v40n2/852.pdf) |
| Lomb-Scargle period-search algorithm (generalized/floating-mean formulation) implemented natively in `Services/PeriodSearchService.cs` | Zechmeister, M. & Kürster, M. 2009, "The generalized Lomb-Scargle periodogram," *A&A* 496, 577 — [full text](https://www.aanda.org/articles/aa/full_html/2009/11/aa11296-08/aa11296-08.html) |
| `FILT` export mapping for filters with no valid AAVSO ShortName (`L`→`CV`, `C`→`CV`, `CBB`→`CR`, `Rc`→`R`, `Ic`→`I`) — confirmed `L` isn't an accepted ShortName, and that AAVSO's own documented practice for Luminance/Clear/CBB imaging is to submit as CV or CR referenced to whichever comp-star band was used | [Filter Band ShortNames API](https://vsx.aavso.org/index.php?view=api.bands), [How to submit and measure images with a clear or luminance filter?](https://www.aavso.org/how-submit-and-measure-images-clear-or-luminance-filter), [Luminance filter](https://www.aavso.org/luminance-filter) |
| Per-point uncertainty formula `Err = √(scatter² + errsnr²)` (comp-to-comp scatter combined in quadrature with the target's own photon/SNR term) matches AAVSO's own VPhot software, and `errsnr` is deliberately **target-only** — folding in each comp's own SNR would double-count noise the scatter term already captures (confirmed independently by derivation + Monte Carlo simulation; see issue #28) | AAVSO Forums, "Uncertainty estimates in ensemble photometry" — Ken Menzies (MZK): *"With respect to the target 1/SNR value, it is based only on the SNR of the target star itself... if the comps were all brighter and one did a sums of squares of those errsnr, the target errsnr would be smaller than it should be."* [Full thread](https://www.aavso.org/uncertainty-estimates-ensemble-photometry) |

---

## Appendix B: PSF photometry vs. difference imaging in crowded fields

**Source**: *"Globular Cluster RR Lyrae Program — Critique of the Proposed Plan, and a
Revised Program for the 0.61 m CDK24"* (internal document, provided by a collaborator;
analysis of a telescope-time proposal for Dimension Point Observatory, Mayhill, NM,
covering M3/M5/M53/NGC 5466 and M2/NGC 6934/NGC 6981/M15 — a different instrument and
cluster sample than VariLab's own NGC 5139/Omega Centauri testing, which is too far
south to observe from that site). Reviewed 2026-08-14.

### The core finding

The document's method-comparison table (§1.3) states, without qualification:

> **PSF photometry** — Fails in cluster cores at any seeing; mandatory failure at 2.5″
> → replaced by **Difference Image Analysis (DIA)**, Alard & Lupton kernel

This matches VariLab's own real-world experience building and testing PSF Fit mode
against NGC 5139 (a considerably more crowded core than any cluster in that document's
sample). Two independent close-neighbor targets (V1786 Cen, V1786's Gaia companion 4.4″
away and 2.2 mag brighter; V1615 Cen, a comparable case) both produced amplitude
inflation relative to their VSX reference values, traced to the same root cause: PSF
fitting has to solve a per-frame flux *split* between blended stars, and for a close,
high-contrast pair, more than one split can fit the pixel data almost equally well.
`qfit`/`flags` (Photutils' own fit-quality metrics) don't reliably distinguish a correct
split from a plausible-but-wrong one — this is a structural property of simultaneous
PSF fitting on blended sources, not an engine bug, and every mitigation tried (grouping
radius, saturation checks, Gaia neighbor seeding, per-frame ePSF rebuilding) failed to
resolve it.

**Why DIA sidesteps this**: DIA never computes absolute flux via multi-star
deblending. It convolves a stable reference/template image to match each new frame's
PSF, subtracts it, and measures the *residual* — a star's own flux change shows up
directly at its catalog position without ever having to decide how much of the
blended light belongs to which star. A constant blend contribution simply subtracts
out. This is why every difference-imaging pipeline built specifically for crowded
fields (Alard & Lupton 1998; Bramich 2008; Bramich et al. 2013, "DanDIA" [19]) exists as a separate method from
PSF photometry rather than a variant of it.

### What this means for VariLab's PSF Fit mode

PSF Fit mode remains valid and useful for **isolated targets** (validated end-to-end
against V1655 Cen: mean-mag and amplitude within ~0.01 mag of Aperture mode, plus 4
extra usable frames). It is **not** the right tool for the close-neighbor crowded-core
case that originally motivated building it — that case needs difference imaging, which
VariLab does not currently implement. This is a real, documented limitation of the
method, not a defect to keep chasing with parameter tuning.

**Update (1.6.0):** several genuine PSF Fit problems found since were fixed: the ePSF
template is no longer oversampled for well-sampled stars (that had made it lumpy and the
fits unstable, with single frames jumping by up to ~0.5 mag), and when the optional
periodic rebuild is used, each block is now built around that frame's own positions; a
per-star aperture correction puts every star on the same scale; the target's neighbors
now come from a complete Gaia search around the target — only neighbors within 15″ and
no more than 2 mag fainter than the target are fitted, at most 12 (those that spill the
most light onto it), and neighbors Gaia lists without a G magnitude are never added to
the fit; and runs over ~200 frames no longer hang. On M15 test data PSF Fit's scatter
is now at or below Aperture's. The structural limit above — a very close, bright neighbor
whose light can be split more than one way — is unchanged.

### Actionable ideas from this document, independent of whether DIA is ever built

- **FWHM-residual crowding regression** (§2.9, called "not optional" in the source
  document) — **implemented**: see `Services/CrowdingFlagService.cs`, wired into the
  Results tab, AAVSO NOTES, and the Excel report's "Crowding Flags" sheet. Comp stars
  are checked directly (magnitude vs. FWHM); the target is checked against
  phase-detrended residuals (`PeriodSearchService.PhaseResiduals`), skipped if the
  period search's best power doesn't clear a confidence floor. Also implemented: a
  **target neighbor pre-flight check** (Comp Stars tab, before Photometry ever runs)
  — see its section above. (A frame-level seeing cutoff was also implemented here at
  one point but was removed in v1.5.1 — it wasn't found to meaningfully affect
  results in practice.)
- **Self-referential crowding limit** (§2.4) — define the crowding limit as the
  cluster-centric radius at which a star's photometric scatter reaches 2× the scatter
  of isolated stars of matched brightness on the *same* frames. Self-calibrates per
  night/dataset rather than depending on an assumed noise floor.
- **Times-of-maximum (O–C) as a blend-resistant measurement** (§2.2) — a constant
  blend contribution shifts mean magnitude and compresses amplitude, but does not move
  the phase of maximum light. For a target where amplitude will never be trustworthy
  by any method (a genuinely close, bright neighbor), epoch-of-maximum timing may still
  be a usable, robust measurement — a fundamentally different thing to optimize for
  than amplitude/mean-mag accuracy. **Implemented in 1.6.0**: Period Analysis times
  every covered maximum and plots O−C (see [Blazhko check](#blazhko-check)).

---

## Appendix C: From Python to C# — How VariLab Was Built

A shorter, more informal note than the rest of this guide — the story of what's native
C# vs. what's still Python under the hood, and what actually got tested along the way,
for anyone curious rather than just looking up how to use a field.

### The Python heritage

VariLab's algorithms trace back to a Python scientific-computing lineage — the same one
TransitLab and its underlying EXOTIC pipeline are built on. Comp-star selection descends
from Geoff Stone's CompStarSelector/exotic-proto project; period search follows the same
generalized Lomb-Scargle formulation `astropy.timeseries.LombScargle` implements by
default. Rather than run that Python code directly (which would mean shipping a Python
interpreter and a stack of scientific packages just to run a few thousand lines of
logic), most of it was rewritten from scratch as native C# — reading the original
algorithm, then reimplementing its math directly in the app's own language, rather than
translating line-by-line.

### What's native C# (no Python at all)

- Comp-star selection (the Stone method) — Gaia DR3/VSP/APASS/GSPC queries, scoring,
  isolation checks
- Aperture photometry — sizing, per-frame centroiding, ensemble combination,
  sigma-clipping
- Period search — the generalized/floating-mean Lomb-Scargle periodogram and phase
  folding
- Period Analysis — AoV, PDM and multi-term Lomb-Scargle, the Fourier model, the Blazhko
  check, multi-frequency prewhitening, the irregular analysis, the type suggestion and
  the VSX comparison (validated against the Python reference on 71 NGC 5139 RR Lyrae:
  71/71 adopted periods matched)
- Transforms — the color-term fit and its application
- FITS header parsing and WCS (sky-to-pixel/pixel-to-sky) math

### What's still real Python — PSF Fit mode

PSF Fit is the one exception, and deliberately so: photutils' empirical-PSF (ePSF)
fitting is a mature, extensively-used implementation that would take a great deal of
work to reproduce faithfully in C#, for a feature that's genuinely optional (Aperture
mode alone covers most use cases). Instead, PSF Fit runs a small bundled Python script
(astropy, photutils, numpy, scipy) inside its own isolated virtual environment under
`%AppData%\VariLab\pyenv` — installed automatically the first time PSF Fit is used (a
one-time "PSF Engine Setup" step), invoked as a background subprocess per run, never
requiring you to already have Python installed. Everything upstream of it (frame
selection, comp-star list, WCS) and downstream of it (ensemble combination, export)
stays C# — Python's involvement is scoped to exactly the one algorithm that benefits
from it.

### What actually got tested

- **Lomb-Scargle**: validated by formulation, not just by running it — the
  generalized/floating-mean variant implemented here is the same one
  `astropy.timeseries.LombScargle` uses by default (Zechmeister & Kürster 2009), not a
  simpler classical periodogram that would give subtly different power values.
- **PSF Fit vs. Aperture**: cross-checked end-to-end on a real, isolated target
  (V1655 Cen) — mean magnitude and amplitude agreed to within ~0.01 mag, and PSF Fit
  additionally recovered 4 frames Aperture mode had rejected outright.
- **A real limitation this testing found, not a theoretical one**: on a target with a
  genuinely close, bright neighbor (a few arcsec), simultaneous PSF fitting can land on
  a plausible-looking but wrong flux split between the two stars — confirmed on two real
  cases (V1786 Cen, V1615 Cen), both showing amplitude inflated well above their known
  VSX reference values, and not something photutils' own fit-quality flags reliably
  catch. This is a structural property of simultaneous PSF fitting on blended sources,
  not a bug in this app or in photutils — the correct tool for that specific case is
  difference-image analysis (DIA), which VariLab doesn't implement.
- **Real bugs, found on real data, not synthetic test cases**: an unrelated bright Gaia
  neighbor silently oversizing the whole run's aperture (KELT-8); a nearby bright star
  hijacking the target's own centroid in a dense cluster field; and, during a routine
  speed audit, a completely unrelated discovery that AAVSO had quietly moved two of the
  URLs this app's own comp-star pipeline depends on, silently degrading every affected
  run for some time before anyone noticed.
- **1.6.0 PSF Fit fixes, tested on M15 (2026)**: building the star model without
  oversampling cut single-frame jumps from up to 0.49 mag to under 0.06 mag, brought PSF
  Fit's scatter to or below Aperture's and made runs about 9× faster; limiting the fitted
  neighbors to those no more than 2 mag fainter brought V0821's PSF−Aperture difference from
  −0.40 to −0.03 mag; and the per-star aperture correction removed offsets of several
  hundredths of a magnitude (one target sat 0.06 mag off its Aperture result). These
  results are from M15 frames; the NGC 5139 cases above predate them.

---

## Appendix D: How VariLab Measures a Star's Brightness (Aperture, PSF Fit, and ePSF)

A plain-English tour of what actually happens when VariLab measures a star — no math
background needed. (A more technical companion is [Appendix C](#appendix-c-from-python-to-c--how-varilab-was-built).)

### The basic question

Every brightness measurement is really answering one question: of all the light that
landed on the camera, how much came from *this* star — not from the sky glow around it,
or from a neighboring star? VariLab offers two ways to answer it, **Aperture** and
**PSF Fit**, and you can run either or both.

### Aperture photometry — the bucket method

Draw a circle around the star, add up all the light inside it, then estimate the sky
background from a thin ring just outside that circle and subtract it. Whatever's left is
the star's light. It's simple, fast, and very robust — the right choice for most stars.
Its one weakness: the circle can't tell whose light is whose, so if another star sits
close to your target, some of that neighbor's light falls inside the circle and gets
counted as the target's. In an empty field that never happens; in a crowded field (like
a globular-cluster core) it can.

![Aperture and sky ring on an isolated star (V0804 Peg) and a blended star (V0953 Peg), M15](Docs/images/aperture_annulus.png)

*VariLab's Auto sizing drawn to scale on one M15 frame: the yellow aperture is 1.7 × FWHM,
the blue sky ring 3 to 5 × FWHM. **A:** V0804 is alone in its circle. **B:** next to V0953
a neighbor's light spills into the circle and is counted as V0953's — the case where a
smaller aperture or PSF Fit helps (see the Aperture Sweep figure in §4). The sky ring may
hold other stars too; the sky level is a clipped median, which leaves most of their light
out.*

### PSF Fit — the shape method

Instead of a fixed circle, PSF Fit uses the fact that every star in a given image has
essentially the same *shape* (see below). It takes that shape and fits it to the
target — and, crucially, can fit the target and any close neighbors **at the same
time**, each with the same shape but its own brightness. Because it solves for all of
them together, it can pull apart light that a plain circle would have lumped into one
blob. That makes it the better tool in crowded fields.

### So what is a "PSF"?

PSF stands for **Point Spread Function**. A star is so far away it's effectively a
single point of light — but by the time that light passes through the atmosphere and
your telescope and lands on the sensor, it's been smeared into a small fuzzy blob a few
pixels across (that smearing is what "seeing" refers to). The PSF is simply the *shape*
of that blob. The key idea: within one image, that shape is almost identical for every
star — bright stars just make a taller version of the same shape, faint stars a shorter
one. So if you know the shape, you can recognize and measure any star in the frame.

### And what's the "e" in ePSF?

There are two ways to describe the blob shape. One is to **assume** a standard
mathematical curve (a bell curve, roughly) — quick, but real star images have subtle
asymmetries, wings, and quirks a formula doesn't capture. The other is to **measure**
the real shape directly from your own image — and that's an **ePSF**, an *empirical* PSF
(empirical = measured from the data, not assumed). VariLab builds its ePSF by finding a
few dozen bright, isolated, unsaturated stars in the reference frame and averaging them
into one template of exactly what a star looks like in that image, then fits that
template to the target and its neighbors. By default one template serves the whole run;
Settings → PSF Fit can rebuild it every N frames (40–50 is a good value) so it follows
changes in seeing through the night. It's a bit
like learning a person's handwriting from many samples so you can read a smudged word
they wrote — rather than assuming everyone writes in the same standard font.

### Keeping every star on the same scale (aperture correction)

Star shape varies slightly across a frame (optics, tilt, focus), but one template is used
for every star. A star a little wider than the template would read slightly too faint, and
a narrower one slightly too bright. Left alone, that shifts your target's absolute magnitude
by a few hundredths of a magnitude or more, depending on which comparison stars you use.

So after fitting, VariLab measures each star in a circle the same size Aperture mode uses
(1.7 × FWHM), with every fitted neighbor removed. It then applies that star's own typical
ratio of circle brightness to fit brightness as **one fixed correction for the whole run**.
Each star's absolute level is corrected, while the PSF fit's frame-to-frame precision and
its handling of neighbors are kept. The correction applied to each star is listed in the
session log.

The **target** gets the comparison stars' median correction, not its own. A circle around a
target in a crowded field also takes in faint stars the fit didn't include and a crowded
sky, so its own ratio is unreliable: on NGC 5139 it made crowded targets read 0.2–0.4 mag
too faint. The comparison stars are isolated by selection, so theirs can be trusted. The
log still shows what the target's own correction would have been.

### Which should I use?

For an isolated target, Aperture is simple and excellent — start there. Reach for PSF
Fit when a neighbor sits close enough that a circle would catch its light (dense or
cluster fields). You can also run both and compare; on an isolated star they should
agree closely. One honest caveat: when a neighbor is extremely close *and* bright, even
simultaneous PSF fitting can mis-split their light — see
[Appendix B](#appendix-b-psf-photometry-vs-difference-imaging-in-crowded-fields) for
when a fundamentally different technique (difference imaging) is needed.

### Under the hood

Aperture photometry is written in native C# (no Python needed). PSF Fit is the one part
of VariLab that runs a small bundled Python engine, because it relies on **photutils** —
a mature, widely-used library in the **astropy** ecosystem — to build the ePSF and do
the simultaneous fitting. That engine uses **astropy** for reading the FITS images,
sky-to-pixel coordinate conversion, background/noise statistics, and time handling, plus
**numpy** and **scipy** for the number-crunching [9][10][11]. It's set up once, automatically, the
first time you use PSF Fit (Photometry tab → PSF Engine Setup) — you don't need Python
installed yourself.

## Appendix E: Why an Aperture curve can look cleaner than PSF Fit in a crowded field

In a dense field like a globular-cluster core, it's common for the **Aperture** light curve
to look *smoother* than the **PSF Fit** curve for the same target. That does **not**
automatically mean Aperture is more accurate — often the opposite.

**The usual cause is a close, blended neighbor.** If another star sits within roughly one
FWHM of your target (well inside the photometry aperture), the two are blended. Gaia will
sometimes even list such a neighbor with *no* G magnitude — a sign that Gaia's own pipeline
could not cleanly separate it.

- **Aperture photometry** sums the target *plus* the overlapping neighbor. A roughly
  constant neighbor adds a stable **zero-point offset (a bias)**, not scatter — so the curve
  looks clean while its absolute magnitude, and possibly its amplitude (blending dilutes a
  variable's swing), is off.
- **PSF Fit** is the technique *designed* to deblend such pairs. Splitting the light of a
  pair only about one FWHM apart is still hard, and any residuals show up as **extra
  scatter**. So the PSF curve can look noisier even though it is attempting the more correct
  measurement — and its larger error bars are honest. (Since v1.6.0, PSF Fit's template is
  no longer oversampled for well-sampled stars, and it fits much more stably; on M15 test
  data its scatter is at or below Aperture's.)

**Takeaway:** "smoother" is not the same as "more accurate." For an isolated, well-exposed
star, Aperture's simplicity wins on precision. For a known-blended target, PSF Fit is the
right tool. Treat a smooth Aperture curve for a crowded target as potentially
carrying a zero-point / amplitude bias, and check whether a close neighbor exists.

Sources: PSF fitting in crowded fields, Stetson 1987 [17]; aperture photometry and its
signal-to-noise, Howell 1989 and the *Handbook of CCD Astronomy* [18] — see
[References](#references).

## Appendix F: Scatter, noise and amplitude — reading a light curve's quality

"Scatter" can mean several different things, and they are easy to mix up. All of them
measure how far points spread out, but they measure it against different things, so they
answer different questions. All are in **magnitudes** (0.024 mag = 24 mmag).

![Scatter vs noise: V0804 Peg, M15, 2026-10-29](Docs/images/scatter_vs_noise.png)

*V0804 Peg (an RR Lyrae star), M15, 2026-10-29, Aperture, 73 frames over 4.1 hours.*
**A:** the light curve. Each point's error bar is its MERR. The orange line is a smoothed
trend (an 11-point running median), standing in for the star's real change. The grey band
is the night's average ± the total spread. **B:** four numbers worked out from those same
73 points.

### The four numbers

- **Total spread** (here 0.071 mag) — the standard deviation of every point around the
  night's average. For a constant star this is the noise. For a variable star it is mostly
  the star itself brightening and fading, so it says little about data quality.
- **Scatter about the trend** (0.033) — the spread around a smoothed curve. Most of the
  real change is removed; what is left is noise plus any change too fast for the
  smoothing to follow (such as an RR Lyrae's rapid rise).
- **Point-to-point scatter** (0.024) — how much each point differs from the one before it.
  VariLab takes the difference between each pair of consecutive points, measures how
  widely those differences spread around their typical (median) value using the median
  absolute deviation (so a few wild points don't inflate it), multiplies by 1.4826 to turn
  it into a standard deviation, and divides by √2 because each difference contains the
  noise of two points. The result is the noise on a single point. Consecutive frames are only minutes
  apart, so the star barely changes between them, and this number is close to the true
  noise even for a variable star. Aperture Sweep uses it to choose an aperture size (see
  [How Aperture Sweep chooses a size](#how-aperture-sweep-chooses-a-size-batch-and-automator)).
- **MERR** (median 0.019) — the uncertainty VariLab writes for each point in the AAVSO
  file. It combines two parts: the target's *predicted* photon noise (from the star and
  sky counts and the detector's gain and read noise) and how much the comp stars disagree
  with each other in that frame — MERR = √(comp disagreement² + photon²), the same formula
  AAVSO's VPhot uses (see [Photometry step 5](#4-photometry-tab)). It is what the noise
  should be if nothing else is going wrong.

### Noise is what is left after calibration

Dark frames, bias and flats remove the parts of the signal that are the *same* in every
frame: the bias offset, average dark current, amp glow, hot pixels and vignetting. They
cannot remove the parts that are *random* in every frame: read noise (a fresh random error
each time the sensor is read out), the random fluctuation of the dark current, and the
photon noise of the star and sky themselves. Those random parts are what MERR estimates.
The master dark carries a little noise of its own; with 15 or more frames it adds only a
few percent to the read noise and, being the same in every frame, adds almost no
frame-to-frame scatter.

### Scatter is not amplitude

**Amplitude** is the star's full swing from brightest to faintest over a whole cycle. It
is not the total spread: a standard deviation is only about a third of the peak-to-peak
range for a smooth light curve. Nor is it the highest point minus the lowest point of one
night: noisy points stick out past the true curve on both ends, and one night usually
covers only part of a cycle (an RR Lyrae period is 13–16 hours; the night above covers a
quarter of V0804's). To measure amplitude, fold several nights on the period in
[Period Analysis](#6-period-analysis-experimental) and read the peak-to-peak of the fitted
curve. Published ranges in VSX are measured that way.

### Judging the scatter

There is no single "good" value of scatter: what is achievable depends on the star's
brightness, the telescope, the exposure and the field, and AAVSO sets no maximum — it asks
for honest uncertainties. So rather than judging scatter against a fixed number, compare it
with two things from the same data: the noise the photons predict (MERR) and the size of the
signal (the star's amplitude).

**1. Point-to-point scatter compared with MERR**

| Scatter ÷ MERR | Meaning |
|---|---|
| about 0.8 – 1.3 | The photometry is as good as the photons allow. The error bars are honest. |
| 1.3 – 2 | Some noise MERR doesn't account for: seeing changes, neighbor light, comp-star differences or flat-field errors. Common in crowded fields, and acceptable. |
| above 2 | Something specific is wrong. Check for a blended neighbor (see [Appendix E](#appendix-e-why-an-aperture-curve-can-look-cleaner-than-psf-fit-in-a-crowded-field)), the crowding flags and the Aperture Sweep's level guard. |
| below about 0.7 | MERR is too large: the error bars overstate the noise. Check the gain and read noise VariLab used (written at the end of the AAVSO NOTES). If the read noise says "app default", enter your camera's real value. |

The extra noise not covered by MERR is √(scatter² − MERR²). For V0804 above that is
√(0.024² − 0.019²) ≈ 0.015 mag.

**2. Scatter compared with the star's amplitude**

| Point-to-point scatter ÷ amplitude | What you can do with the data |
|---|---|
| below 1/10 | The light-curve shape is clear: rise time, bumps, Blazhko changes. |
| 1/10 – 1/4 | The period and times of maximum are reliable; fine detail in the shape is not. |
| above 1/4 | Only the period of a strong, regular signal, and only with many nights. |

For an RR Lyrae with a 0.8 mag amplitude, scatter below 0.08 mag shows the shape clearly. For
a low-amplitude star (0.1 mag) the same 0.08 mag of scatter would hide it almost
completely.

Sources: photon, sky and read noise in aperture photometry, Howell 1989 and the
*Handbook of CCD Astronomy* [18]; AAVSO's *Guide to CCD/CMOS Photometry* [40] — see
[References](#references).

---

## References

All sources cited in this guide, by number. Papers link to their ADS abstract page, DOI or
arXiv preprint; software and services link to their home page. AAVSO guidance behind
specific design decisions is listed with each decision in
[Appendix A](#appendix-a-sources-for-aavso-related-design-decisions).

**Software, catalogs and services**
- **[1]** Stone, G. — *CompStarSelector* / *exotic-proto*: the comparison-star vetting approach
  the Stone method is ported from. [github.com/geofstone/exotic-proto](https://github.com/geofstone/exotic-proto)
- **[2]** Gaia Collaboration, Vallenari, A., et al. 2023, *A&A* 674, A1 — Gaia DR3: comp-star
  candidates, astrometry, proper motions and BP−RP colors. [ADS](https://ui.adsabs.harvard.edu/abs/2023A%26A...674A...1G/abstract) ·
  [Gaia archive](https://gea.esac.esa.int/archive/)
- **[3]** Gaia Collaboration, Montegriffo, P., et al. 2023, *A&A* 674, A33 — Gaia DR3 synthetic
  photometry (GSPC): comp-star magnitudes and the Transforms standard magnitudes. [ADS](https://ui.adsabs.harvard.edu/abs/2023A%26A...674A..33G/abstract)
- **[4]** AAVSO — VSP comparison-star charts, the VSX index (target resolution, variable-star
  exclusion), the Extended Format, WebObs and the AID used by Vet Magnitude. [aavso.org](https://www.aavso.org)
- **[5]** APASS — AAVSO Photometric All-Sky Survey, a comp-star magnitude source. [aavso.org/apass](https://www.aavso.org/apass)
- **[6]** NASA Exoplanet Archive (Caltech/IPAC) — a target name → RA/Dec resolver.
  [exoplanetarchive.ipac.caltech.edu](https://exoplanetarchive.ipac.caltech.edu)
- **[7]** SIMBAD astronomical database, CDS, Strasbourg — the general target name → RA/Dec
  resolver. [simbad.cds.unistra.fr](https://simbad.cds.unistra.fr)
- **[8]** MicroObservatory Robotic Telescope Network (Center for Astrophysics | Harvard &
  Smithsonian) — a common source of the frames VariLab processes.
  [MicroObservatory](https://mo-www.cfa.harvard.edu/MicroObservatory/)
- **[9]** astropy — FITS I/O, WCS, coordinates, time and statistics in the PSF Fit engine.
  [astropy.org](https://www.astropy.org)
- **[10]** photutils (astropy-affiliated) — ePSF construction and PSF fitting in PSF Fit mode.
  [photutils.readthedocs.io](https://photutils.readthedocs.io)
- **[11]** NumPy and SciPy — numerical routines in the PSF Fit engine. [numpy.org](https://numpy.org) ·
  [scipy.org](https://scipy.org)
- **[25]** Watson, C. L., Henden, A. A. & Price, A. 2006, *SASS* 25, 47 — The International
  Variable Star Index (VSX), used for the Period Analysis comparison. [ADS](https://ui.adsabs.harvard.edu/abs/2006SASS...25...47W/abstract) ·
  [VSX](https://www.aavso.org/vsx/)

**Period search and frequency analysis**
- **[12]** Zechmeister, M. & Kürster, M. 2009, *A&A* 496, 577 — the generalized/floating-mean
  Lomb-Scargle periodogram (Results-tab period search). [ADS](https://ui.adsabs.harvard.edu/abs/2009A%26A...496..577Z/abstract)
- **[13]** Schwarzenberg-Czerny, A. 1989, *MNRAS* 241, 153 — analysis of variance (AoV) for period
  search; and 1996, *ApJ* 460, L107 — fast, statistically optimal multi-harmonic AoV. The primary
  Period Analysis method and its false-alarm probability. [ADS 1989](https://ui.adsabs.harvard.edu/abs/1989MNRAS.241..153S/abstract) ·
  [ADS 1996](https://ui.adsabs.harvard.edu/abs/1996ApJ...460L.107S/abstract)
- **[14]** Stellingwerf, R. F. 1978, *ApJ* 224, 953 — Phase Dispersion Minimization (PDM).
  [ADS](https://ui.adsabs.harvard.edu/abs/1978ApJ...224..953S/abstract)
- **[24]** Breger, M., Stich, J., Garrido, R., et al. 1993, *A&A* 271, 482 — the amplitude
  signal-to-noise ≥ 4 criterion for accepting a frequency (about 99.9% confidence).
  [ADS](https://ui.adsabs.harvard.edu/abs/1993A%26A...271..482B/abstract)
- **[26]** Lomb, N. R. 1976, *Ap&SS* 39, 447 — least-squares frequency analysis of unequally
  spaced data. [ADS](https://ui.adsabs.harvard.edu/abs/1976Ap%26SS..39..447L/abstract)
- **[27]** Scargle, J. D. 1982, *ApJ* 263, 835 — the Lomb-Scargle periodogram and its
  significance. [ADS](https://ui.adsabs.harvard.edu/abs/1982ApJ...263..835S/abstract)
- **[28]** VanderPlas, J. T. 2018, *ApJS* 236, 16 — understanding the Lomb-Scargle periodogram,
  including false-alarm probabilities and the number of independent frequencies. [ADS](https://ui.adsabs.harvard.edu/abs/2018ApJS..236...16V/abstract)
- **[36]** Loumos, G. L. & Deeming, T. J. 1978, *Ap&SS* 56, 285 — the frequency resolution
  (about 1.5/T) needed to separate two close frequencies. [ADS](https://ui.adsabs.harvard.edu/abs/1978Ap%26SS..56..285L/abstract)

**RR Lyrae, Blazhko and classification**
- **[20]** Szeidl, B. & Jurcsik, J. 2009, *Communications in Asteroseismology* 160, 17 — the
  frequency spectrum of a periodically modulated oscillation (multiplets, asymmetric side peaks,
  doublets). [arXiv:0906.3987](https://arxiv.org/abs/0906.3987)
- **[21]** Benkő, J. M., et al. 2010, *MNRAS* 409, 1585 — Kepler RR Lyrae light curves; Blazhko
  side-peak analysis after prewhitening. [ADS](https://ui.adsabs.harvard.edu/abs/2010MNRAS.409.1585B/abstract) · [arXiv:1007.3928](https://arxiv.org/abs/1007.3928)
- **[22]** Alcock, C., et al. 2003, *ApJ* 598, 597 — MACHO LMC RRab frequency analysis; Blazhko
  doublets/triplets and the asymmetry Q. [ADS](https://ui.adsabs.harvard.edu/abs/2003ApJ...598..597A/abstract) ·
  [arXiv:astro-ph/0308019](https://arxiv.org/abs/astro-ph/0308019)
- **[23]** Moskalik, P. & Poretti, E. 2003, *A&A* 398, 213 — OGLE-1 bulge RR Lyrae: prewhitening,
  then classification by the remaining side peaks (RR-BL triplets, RR-ν1 doublets); doublets as
  possible non-radial modes. [A&A](https://www.aanda.org/articles/aa/full/2003/04/aah3974/aah3974.right.html) ·
  [arXiv:astro-ph/0211296](https://arxiv.org/abs/astro-ph/0211296)
- **[31]** Simon, N. R. & Lee, A. S. 1981, *ApJ* 248, 291 — Fourier decomposition of Cepheid light
  curves (the R21/φ21 parameters). [ADS](https://ui.adsabs.harvard.edu/abs/1981ApJ...248..291S/abstract)
- **[32]** Simon, N. R. & Teays, T. J. 1982, *ApJ* 261, 586 — Fourier decomposition of RR Lyrae
  light curves. [ADS](https://ui.adsabs.harvard.edu/abs/1982ApJ...261..586S/abstract)
- **[33]** Kovács, G. & Kupi, G. 2007, *A&A* 462, 1007 — Fourier parameters of RR Lyrae stars
  by template fitting. [DOI](https://doi.org/10.1051/0004-6361:20066050) · [arXiv:astro-ph/0610823](https://arxiv.org/abs/astro-ph/0610823)
- **[34]** Morgan, S. M., Wahl, J. N. & Wieckhorst, R. M. 2007, *MNRAS* 374, 1421 — Fourier-based
  relations for first-overtone (RRc) RR Lyrae. [arXiv:astro-ph/0506348](https://arxiv.org/abs/astro-ph/0506348)
- **[35]** Skarka, M. 2014, *MNRAS* 445, 1584 — characteristics (including amplitudes) of bright
  RRab stars from ASAS and SuperWASP. [ADS](https://ui.adsabs.harvard.edu/abs/2014MNRAS.445.1584S/abstract)

**Irregular variability**
- **[29]** von Neumann, J. 1941, *Annals of Mathematical Statistics* 12, 367 — the ratio of the
  mean square successive difference to the variance (von Neumann ratio). [DOI](https://doi.org/10.1214/aoms/1177731677)
- **[30]** Sokolovsky, K. V., et al. 2017, *MNRAS* 464, 274 — comparison of variability indices
  for finding variable stars. [ADS](https://ui.adsabs.harvard.edu/abs/2017MNRAS.464..274S/abstract)
- **[37]** Simonetti, J. H., Cordes, J. M. & Heeschen, D. S. 1985, *ApJ* 296, 46 — the structure
  function for characteristic variability timescales. [ADS](https://ui.adsabs.harvard.edu/abs/1985ApJ...296...46S/abstract)
- **[38]** Edelson, R. A. & Krolik, J. H. 1988, *ApJ* 333, 646 — the discrete correlation
  function for unevenly sampled data. [ADS](https://ui.adsabs.harvard.edu/abs/1988ApJ...333..646E/abstract)

**Photometry and crowded fields**
- **[15]** Evans, D. W., et al. 2018, *A&A* 616, A4 — the Gaia G → Johnson V polynomial (last-resort
  comp-star magnitude). [ADS](https://ui.adsabs.harvard.edu/abs/2018A%26A...616A...4E/abstract) · [arXiv:1804.09368](https://arxiv.org/abs/1804.09368)
- **[16]** Riello, M., et al. 2021, *A&A* 649, A3 — Gaia EDR3 photometric content and
  validation: the Gaia → Johnson-Cousins V/R/I transforms of Table C.2 (target magnitude
  estimate, Vet Magnitude) and the corrected BP/RP flux excess C* that flags stars with
  blended BP−RP colors (Transforms). [ADS](https://ui.adsabs.harvard.edu/abs/2021A%26A...649A...3R/abstract) ·
  [DOI](https://doi.org/10.1051/0004-6361/202039587)
- **[17]** Stetson, P. B. 1987, *PASP* 99, 191 — DAOPHOT: PSF photometry in crowded fields.
  [DOI](https://doi.org/10.1086/131977)
- **[18]** Howell, S. B. 1989, *PASP* 101, 616 — two-dimensional aperture photometry, its
  signal-to-noise and optimal apertures ([DOI](https://doi.org/10.1086/132477)); and Howell, S. B.
  2006, *Handbook of CCD Astronomy*, 2nd ed., Cambridge University Press.
- **[19]** Alard, C. & Lupton, R. H. 1998, *ApJ* 503, 325; Bramich, D. M. 2008, *MNRAS* 386, L77;
  Bramich, D. M., et al. 2013, *MNRAS* 428, 2275 — difference-image analysis (DIA) for crowded
  fields; not implemented in VariLab, cited as the right tool for the close-blend case.
  [ADS 1998](https://ui.adsabs.harvard.edu/abs/1998ApJ...503..325A/abstract) · [ADS 2008](https://ui.adsabs.harvard.edu/abs/2008MNRAS.386L..77B/abstract) · [ADS 2013](https://ui.adsabs.harvard.edu/abs/2013MNRAS.428.2275B/abstract)

**Color transformation (Transforms tab)**
- **[39]** Henden, A. A. & Kaitchuck, R. H. 1982, *Astronomical Photometry*, Van Nostrand
  Reinhold (2nd ed. Willmann-Bell, 1990) — the standard transformation equations
  (standard − instrumental = zero point + color term × color). [ADS](https://ui.adsabs.harvard.edu/abs/1982asph.book.....H/abstract)
- **[40]** AAVSO, *Guide to CCD/CMOS Photometry* — transformation coefficients and why AAVSO
  prefers transformed data. [aavso.org](https://www.aavso.org/ccd-camera-photometry-guide)
- **[41]** Efron, B. 1979, *Annals of Statistics* 7, 1 — the bootstrap, used for the color
  term's uncertainty. [DOI](https://doi.org/10.1214/aos/1176344552)
- **[42]** AAVSO, *Transforming Ensembles* — applying a color term to ensemble photometry.
  [aavso.org](https://www.aavso.org/transforming-ensembles)
- **[43]** Ofek, E. O. et al. 2012, *PASP* 124, 62 — the Palomar Transient Factory
  photometric calibration: single-filter data calibrated with a zero point and a color
  term times the SDSS catalog color. [DOI](https://doi.org/10.1086/664065) · [arXiv:1112.4851](https://arxiv.org/abs/1112.4851)
- **[44]** Masci, F. J. et al. 2019, *PASP* 131, 018003 — the Zwicky Transient Facility
  pipeline: each single-filter image calibrated with a zero point and a color term times
  the Pan-STARRS1 catalog color. [DOI](https://doi.org/10.1088/1538-3873/aae8ac) · [arXiv:1902.01872](https://arxiv.org/abs/1902.01872)
- **[45]** Landolt, A. U. 1992, *AJ* 104, 340 — UBVRI photometric standard stars in the
  magnitude range 11.5–16.0 around the celestial equator: the Selected Area (SA) standard
  fields. [ADS](https://ui.adsabs.harvard.edu/abs/1992AJ....104..340L) · VizieR II/183A
- **[46]** Stetson, P. B. 2000, *PASP* 112, 925 — Homogeneous photometry for star clusters
  and resolved galaxies. II. Photometric standard stars (standard fields including NGC 188
  and NGC 7790). [ADS](https://ui.adsabs.harvard.edu/abs/2000PASP..112..925S) · [arXiv:astro-ph/0004144](https://arxiv.org/abs/astro-ph/0004144)
- **[47]** Montgomery, K. A., Marschall, L. A. & Janes, K. A. 1993, *AJ* 106, 181 — CCD
  photometry of the old open cluster M67, intended in part as a general calibration of
  CCD UBVI photometry. [DOI](https://doi.org/10.1086/116628) · VizieR J/AJ/106/181
