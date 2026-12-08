"""
psf_engine.py — headless PSF-fit photometry engine, Phase 1 prototype.

Standalone, no GUI. Reads a JSON job file describing a target, a comparison-star
ensemble, and a directory of plate-solved FITS frames; for every frame, builds a fresh
empirical PSF (ePSF) from isolated field stars, fits the target + comp ensemble (and
any catalog neighbor close enough to overlap them) SIMULTANEOUSLY against that ePSF,
and writes one row per frame to an output CSV.

This is meant to be a drop-in replacement for Pass 1 (raw per-frame flux extraction)
of VariLab's existing aperture-photometry pipeline (PhotometryService.cs) — Pass 2
(ensemble bias correction, weighted-median combination, sigma-clipping) is unchanged
and stays in C#, reading this script's output CSV the same way it currently reads
per-frame aperture flux.

Job JSON schema:
{
  "input_dir": "C:\\path\\to\\fits",
  "output_csv": "C:\\path\\to\\output.csv",
  "target": {"ra": 201.69700, "dec": -47.47947, "label": "Target"},
  "comps": [
    {"ra": 201.7010, "dec": -47.4820, "mag": 14.21, "label": "C1"},
    ...
  ],
  "group_radius_mult": 3.0,      # optional, x FWHM — how far a catalog neighbor can be
                                  # and still be pulled into the same simultaneous fit
  "isolation_mult": 4.0,         # optional, x FWHM — min separation for an ePSF-building
                                  # star to count as "isolated"
  "min_snr": 5.0,                # optional — a fitted flux below this SNR is rejected
                                  # outright rather than kept as a low-confidence point
  "neighbor_search_radius_arcsec": 15.0, # optional — Gaia cone search radius around the
                                  # TARGET only (not comps) for a real, known close
                                  # neighbor to always seed into the fit every frame,
                                  # rather than relying on the residual-finder to
                                  # rediscover it — confirmed unreliable on real data
                                  # (V1786 Cen): the finder didn't group a known 4.4"
                                  # neighbor with the target on every frame, so the
                                  # target's own single-star fit silently absorbed
                                  # the neighbor's flux on those frames instead.
  "max_qfit": 3.0,                # optional — reject a fit whose qfit (sum of abs
                                  # residuals / fitted flux; 0 = perfect fit) exceeds
                                  # this. Matches MAOPhot's own "Max qfit" setting —
                                  # its HelpFile explicitly names this as the intended
                                  # way to catch a fit that "succeeded" (no flags) but
                                  # doesn't actually match the data well.
  "saturation_adu": 60000.0       # optional — MAOPhot's own default "Linearity Limit".
                                  # Any star (target, comp, seeded neighbor, or ePSF-
                                  # calibration star) whose peak pixel exceeds this is
                                  # excluded — matches VariLab's own C# saturation
                                  # convention (PsfService.EstimateSaturation) in spirit.
}

Usage: python psf_engine.py job.json
"""

import copy
import json
import os
import sys

# Issue #59: pin every BLAS / OpenMP thread pool to a single thread BEFORE numpy (or anything
# that imports it) loads. On a many-core box each numpy/OpenBLAS import otherwise spins up one
# thread per core; multiplied by N worker processes that is N×cores threads, and every thread
# reserves a stack/arena — which exhausted system *commit* memory and OOM-killed runs on the
# 24-core machine (see #59/#60). Real parallelism here comes from worker PROCESSES
# (ProcessPoolExecutor below), not BLAS threads, so one thread per process is correct and costs
# no throughput. setdefault() so an explicit value from the caller (PhotometryService sets these
# too) still wins. On Windows 'spawn' each worker re-imports this module, so this also runs in
# every worker before its own numpy import.
for _thr_var in ("OMP_NUM_THREADS", "OPENBLAS_NUM_THREADS", "MKL_NUM_THREADS",
                 "NUMEXPR_NUM_THREADS", "VECLIB_MAXIMUM_THREADS"):
    os.environ.setdefault(_thr_var, "1")

from concurrent.futures import ProcessPoolExecutor, as_completed
from pathlib import Path

import numpy as np
from astropy.io import fits
from astropy.stats import sigma_clipped_stats
from astropy.table import Table
from astropy.time import Time
from astropy.wcs import WCS
from photutils.background import LocalBackground, MMMBackground
from photutils.detection import DAOStarFinder
from photutils.psf import EPSFBuilder, IterativePSFPhotometry, SourceGrouper, extract_stars

# Work around a real astropy==7.2.0 / photutils==2.3.0 incompatibility (confirmed on this
# exact pinned combo, the same one MAOPhot's own requirements.txt specifies): EPSFBuilder's
# internal per-star fit (photutils/psf/epsf.py -> photutils.utils.cutouts._overlap_slices ->
# astropy.nddata.utils.overlap_slices) sometimes calls astropy's overlap_slices with
# small_array_shape as a numpy array rather than a plain tuple. astropy's own top-of-function
# normalization only wraps *scalar* inputs into a tuple, so an already-array-like
# small_array_shape passes through unchanged, and the `small_array_shape != (0, 0)` check
# later in that function does an element-wise array comparison instead of the intended scalar
# one, raising "ValueError: truth value of an array... is ambiguous" instead of the
# PartialOverlapError/NoOverlapError photutils expects and normally handles gracefully (that's
# the "star cannot be fit because its fitting region extends beyond..." warning seen
# elsewhere). Coercing to a plain int tuple before the real function runs restores the
# intended behavior — a real star that's genuinely too close to its cutout edge still (and
# correctly) produces that same graceful warning instead of crashing the whole run.
import photutils.utils.cutouts as _pu_cutouts

_orig_overlap_slices = _pu_cutouts.overlap_slices


def _patched_overlap_slices(large_array_shape, small_array_shape, position, mode="partial"):
    if not isinstance(small_array_shape, tuple) or not all(isinstance(v, int) for v in small_array_shape):
        small_array_shape = tuple(int(v) for v in np.atleast_1d(small_array_shape))
    return _orig_overlap_slices(large_array_shape, small_array_shape, position, mode=mode)


_pu_cutouts.overlap_slices = _patched_overlap_slices

# Each photutils module binds its own name for overlap_slices ("from astropy.nddata import
# overlap_slices"), so patching only cutouts left the others exposed. Issue #76's aperture
# correction hit exactly that: make_residual_image -> photutils.datasets.images.make_model_image
# raised the same "truth value of an array is ambiguous" whenever a fitted source sat right on
# the crop edge, and the target's correction was silently lost for that frame (~55 frames per
# 447-frame NGC 5139 run; reproduced on M15 frame 11). Patch every module-level binding.
import importlib as _importlib

for _modname in ("photutils.datasets.images", "photutils.psf._components",
                 "photutils.psf.epsf_builder", "photutils.psf.epsf_stars",
                 "photutils.centroids.core"):
    try:
        _m = _importlib.import_module(_modname)
        if getattr(_m, "overlap_slices", None) is _orig_overlap_slices:
            _m.overlap_slices = _patched_overlap_slices
    except Exception:
        pass   # module absent/renamed in this photutils version: nothing to patch


def log(msg):
    # Plain, line-buffered stdout — matches the "Frame i/N: filename" style the C# side
    # (IProgress<string>) already expects from other engines (see TransitLab/EXOTIC).
    print(msg, flush=True)


def _centroid_cols(tbl):
    """Return (x, y) centroid columns from a photutils source/star table.

    photutils 3.0 renamed the DAOStarFinder result columns 'xcentroid'/'ycentroid' ->
    'x_centroid'/'y_centroid' and deprecated the old names (removed in 4.0) — issue #57.
    photutils >=3.0 reports the new names in .colnames (accessing the old names warns); pre-3.0
    reports the old names. Pick whichever the table actually exposes so no deprecated column is
    touched on 3.0+ while an older photutils still works.
    """
    xcol = "x_centroid" if "x_centroid" in tbl.colnames else "xcentroid"
    ycol = "y_centroid" if "y_centroid" in tbl.colnames else "ycentroid"
    return tbl[xcol], tbl[ycol]


def load_job(path):
    with open(path, "r", encoding="utf-8") as f:
        job = json.load(f)
    job.setdefault("group_radius_mult", 3.0)
    job.setdefault("isolation_mult", 4.0)
    job.setdefault("min_snr", 5.0)
    job.setdefault("neighbor_search_radius_arcsec", 15.0)
    job.setdefault("max_qfit", 3.0)
    job.setdefault("saturation_adu", 60000.0)
    job.setdefault("epsf_rebuild_interval", 0)   # 0 = single static ePSF; >0 = rebuild every N frames
    job.setdefault("max_parallel_workers", 0)    # 0 = use the built-in default (see main())
    return job


def is_saturated(image, cx, cy, saturation_adu, radius=3):
    """True if any pixel within `radius` of (cx, cy) meets or exceeds the saturation
    level — matches VariLab's own C# convention (PsfService.EstimateSaturation) in
    spirit. Used both for target/comp/neighbor stars and for candidate ePSF-calibration
    stars: MAOPhot's HelpFile calls this check "much-needed" for the former and applies
    it to the latter too (Find Peaks discards saturated peaks before they can corrupt
    the ePSF model)."""
    rows, cols = image.shape
    ix, iy = int(round(cx)), int(round(cy))
    y0, y1 = max(0, iy - radius), min(rows, iy + radius + 1)
    x0, x1 = max(0, ix - radius), min(cols, ix + radius + 1)
    if y0 >= y1 or x0 >= x1:
        return True  # fully off-image — treat as unusable, same as saturated
    return bool(np.max(image[y0:y1, x0:x1]) >= saturation_adu)


def _find_target_neighbors_impl(target_ra, target_dec, radius_arcsec, max_delta_mag):
    """The actual Gaia cone search — see find_target_neighbors() for the docstring. Kept as a
    separate function so find_target_neighbors() can run it under a hard wall-clock timeout."""
    from astroquery.gaia import Gaia
    from astropy.coordinates import SkyCoord
    import astropy.units as u

    coord = SkyCoord(ra=target_ra, dec=target_dec, unit="deg")
    radius = radius_arcsec * u.arcsec
    job = Gaia.cone_search_async(coord, radius=radius)
    results = job.get_results()
    if results is None or len(results) == 0:
        return []

    target_gmag = None
    candidates = []
    for row in results:
        ra, dec = float(row["ra"]), float(row["dec"])
        gmag = float(row["phot_g_mean_mag"]) if row["phot_g_mean_mag"] is not None else None
        sep_arcsec = coord.separation(SkyCoord(ra=ra, dec=dec, unit="deg")).arcsec
        if sep_arcsec < 1.5:
            target_gmag = gmag  # the target's own Gaia match
            continue
        candidates.append((ra, dec, sep_arcsec, gmag))

    if target_gmag is None:
        log("Gaia neighbor lookup: couldn't identify the target's own match to use as a "
            "brightness reference — skipping magnitude filtering, keeping none to be safe.")
        return []

    neighbors = [(ra, dec, sep, gmag) for ra, dec, sep, gmag in candidates
                 if gmag is not None and gmag <= target_gmag + max_delta_mag]
    # #78 follow-up: same cap as GaiaCompService (MaxTargetNeighbors) — keep the stars that spill
    # the most light onto the target (relative brightness / distance^2), since fit time grows
    # steeply with the count in cluster cores (NGC 5139 V1668, 42 neighbors: ~3.4 min/frame).
    if len(neighbors) > MAX_TARGET_NEIGHBORS:
        neighbors.sort(key=lambda n: -(10 ** (-0.4 * (n[3] - target_gmag)) / max(n[2], 1.0) ** 2))
        neighbors = neighbors[:MAX_TARGET_NEIGHBORS]
    neighbors.sort(key=lambda n: n[2])
    return [(ra, dec) for ra, dec, _sep, _g in neighbors]


MAX_TARGET_NEIGHBORS = 12   # keep in step with GaiaCompService.MaxTargetNeighbors


def find_target_neighbors(target_ra, target_dec, radius_arcsec, max_delta_mag=2.0, timeout_sec=20):
    # max_delta_mag 2.0 (was 3.5) matches GaiaCompService's list, issue #78: seeding faint close
    # stars into the fit stole the target's light (M15 V0821 PSF-Aperture -0.05 -> -0.40).
    """One-time Gaia cone search around the TARGET's own position — a real, known close
    companion (confirmed on V1786 Cen: 4.4" away, 2.2 mag brighter) needs to be seeded into
    every frame's fit explicitly, since relying on the residual-finder to rediscover it
    fresh each frame was confirmed unreliable on real data (it didn't group the neighbor
    with the target on every frame, so the target's own single-star fit silently absorbed
    the neighbor's flux on the frames where it wasn't caught).

    Magnitude-filtered, not just radius-filtered — confirmed necessary on real data: a plain
    15" cone search in this crowded cluster core returned 49 other Gaia sources, nearly all
    of them 5+ mag fainter (G~18-21 against the target's own G~14.3) and irrelevant to the
    photometry. Only sources within max_delta_mag of the target's own Gaia G magnitude (its
    own nearest cone-search match) are kept — this correctly narrows the V1786 Cen case down
    to just its one real, meaningfully-bright companion (G=12.03, 2.24 mag brighter, easily
    passes) while dropping the noise.

    Returns a list of (ra, dec) tuples, brightest-first. Best effort: returns an empty list
    (not an error) on ANY failure — network error, or (critically) the query taking too long.

    Hard wall-clock timeout: the astroquery Gaia TAP call has no reliable internal timeout, so
    when ESA's server hangs it can block for many minutes (observed: a run stalled ~21 min on a
    single frozen cone search, engine at 0% CPU). Before the macOS SSL cert fix this call failed
    instantly and cost nothing; once it actually ran, a hung server could stall the WHOLE PSF Fit
    at its very first step. It now runs in a daemon thread that we join for at most timeout_sec;
    if it hasn't returned by then we abandon it (the thread dies with the process) and continue —
    the target is simply fit as isolated, exactly as it was when this lookup used to fail fast."""
    import threading

    box = {"result": []}
    done = threading.Event()

    def _worker():
        try:
            box["result"] = _find_target_neighbors_impl(
                target_ra, target_dec, radius_arcsec, max_delta_mag)
        except Exception as ex:
            log(f"Gaia neighbor lookup failed (continuing without it): {ex}")
        finally:
            done.set()

    threading.Thread(target=_worker, daemon=True).start()
    if not done.wait(timeout_sec):
        log(f"Gaia neighbor lookup exceeded {timeout_sec}s (ESA server slow/unreachable) — "
            f"continuing without it; target will be fit as an isolated star.")
        return []
    return box["result"]


def image_hdu(hdul):
    """Issue #81 — the HDU that holds the image: the primary HDU for a plain FITS file, or the
    compressed-image extension (CompImageHDU, decompressed by astropy on access) for a Rice/GZIP
    tile-compressed .fz file, whose primary HDU is an empty shell. Its .header is the logical image
    header (WCS, DATE-OBS, FILTER, ...) either way."""
    for h in hdul:
        if getattr(h, "is_image", False) and int(h.header.get("NAXIS", 0) or 0) >= 2:
            return h
    return hdul[0]


def read_frame(path):
    """(header, float image) for one frame — plain FITS or .fz (issue #81)."""
    with fits.open(path) as hdul:
        h = image_hdu(hdul)
        return h.header, h.data.astype(float)


def list_fits(input_dir, exclude=None):
    """Only real science frames — confirmed on real data that a calibration directory can
    have master bias/dark/flat frames sitting right next to the light frames (same folder,
    same .fits extension, no naming convention to reliably distinguish them by filename
    alone: this dataset's were named "mbias.fits"/"mdark.fits"/"mflat.fits", but nothing
    guarantees that convention elsewhere). IMAGETYP is the standard, reliable way to tell
    them apart — checking it here means a bias/dark/flat frame is silently excluded before
    it can ever reach the photometry loop and be measured as if it were a real observation
    of the target."""
    exts = (".fits", ".fit", ".fts", ".fz")   # .fz = tile-compressed (issue #81)
    candidates = sorted(p for p in Path(input_dir).iterdir() if p.suffix.lower() in exts)
    # Issue #64 — frames the user excluded in VariLab's Field Viewer (names, case-insensitive).
    excluded = {str(n).lower() for n in (exclude or [])}
    if excluded:
        kept = [p for p in candidates if p.name.lower() not in excluded]
        log(f"Skipping {len(candidates) - len(kept)} frame(s) excluded in the Field Viewer")
        candidates = kept

    files = []
    for p in candidates:
        try:
            with fits.open(p) as hdul:
                imagetyp = str(image_hdu(hdul).header.get("IMAGETYP", "")).strip().upper()
        except Exception:
            imagetyp = ""
        # Skip only frames whose IMAGETYP clearly marks them as calibration
        # (bias/dark/flat/zero). Everything else — "LIGHT", "LIGHT FRAME", "Light",
        # "SCIENCE", "OBJECT", or a blank IMAGETYP — is treated as a real observation.
        # Issue #26: the old check required IMAGETYP to equal exactly "LIGHT" and wrongly
        # rejected common spellings like "LIGHT FRAME" (written by NINA and others),
        # skipping every frame and leaving 0 accepted. Keying off the calibration types we
        # actually want to exclude (a deny-list) is the real intent, and is robust to however
        # a given capture program spells its light frames.
        if imagetyp and any(k in imagetyp for k in ("BIAS", "DARK", "FLAT", "ZERO")):
            log(f"Skipping calibration frame: {p.name} (IMAGETYP={imagetyp})")
            continue
        files.append(p)
    return files


def get_jd(header):
    date_obs = header.get("DATE-OBS")
    if date_obs is None:
        return None
    try:
        return Time(date_obs, format="isot", scale="utc").jd
    except Exception:
        try:
            return Time(date_obs, scale="utc").jd
        except Exception:
            return None


def sky_to_pixel(wcs, ra, dec):
    x, y = wcs.all_world2pix(ra, dec, 0)
    return float(x), float(y)


def estimate_fwhm_px(data, mean, std, positions, box=15):
    """Rough FWHM estimate (2nd-moment, not a fit) from a handful of bright, presumably
    isolated stars — used only to size the ePSF-building/grouping radii below, refined
    implicitly every frame since it's recomputed fresh each time."""
    r = box // 2
    fwhms = []
    for x, y in positions:
        ix, iy = int(round(x)), int(round(y))
        if ix - r < 0 or iy - r < 0 or ix + r >= data.shape[1] or iy + r >= data.shape[0]:
            continue
        cut = data[iy - r:iy + r + 1, ix - r:ix + r + 1].astype(float) - mean
        cut[cut < 0] = 0
        total = cut.sum()
        if total <= 0:
            continue
        yy, xx = np.mgrid[0:cut.shape[0], 0:cut.shape[1]]
        cx = (xx * cut).sum() / total
        cy = (yy * cut).sum() / total
        varx = (cut * (xx - cx) ** 2).sum() / total
        vary = (cut * (yy - cy) ** 2).sum() / total
        sigma = np.sqrt(max(varx, 0) + max(vary, 0)) / np.sqrt(2)
        fwhm = sigma * 2.3548
        if 1.0 < fwhm < box:
            fwhms.append(fwhm)
    return float(np.median(fwhms)) if fwhms else 4.0


def build_epsf(data, mean, std, exclude_xy, isolation_px, size=25, saturation_adu=60000.0):
    """Detect stars, keep only ones isolated from every other detection AND from the
    target/comp positions (exclude_xy) by at least isolation_px, then fit an empirical
    PSF (Anderson & King 2000-style) from their cutouts — same approach MAOPhot uses.
    Also drops any saturated candidate — MAOPhot's own Find Peaks step explicitly
    excludes saturated peaks before they can corrupt the ePSF model; a clipped,
    saturated profile doesn't represent the true PSF shape."""
    finder = DAOStarFinder(fwhm=isolation_px / 2.0, threshold=8.0 * std)
    sources = finder(data - mean)
    if sources is None or len(sources) < 5:
        return None, None

    _sx, _sy = _centroid_cols(sources)
    xy = np.column_stack([_sx, _sy])

    # Isolation filter: drop any detection with another detection, or a target/comp
    # position, closer than isolation_px — these are exactly the stars we do NOT trust
    # for building a clean PSF model (they're the ones a real fit would need to deblend).
    # Also drop any saturated candidate here.
    keep = np.ones(len(xy), dtype=bool)
    for i, (x, y) in enumerate(xy):
        if is_saturated(data, x, y, saturation_adu):
            keep[i] = False
            continue
        d_other = np.hypot(xy[:, 0] - x, xy[:, 1] - y)
        d_other[i] = np.inf
        if d_other.min() < isolation_px:
            keep[i] = False
            continue
        if exclude_xy:
            d_ex = min(np.hypot(ex - x, ey - y) for ex, ey in exclude_xy)
            if d_ex < isolation_px:
                keep[i] = False

    # Also drop any candidate whose cutout would touch the crop edge — extract_stars()
    # already skips these with a warning, but on real data a partially-clipped cutout
    # occasionally hit a photutils internal bug (ambiguous truth value comparing an
    # overlap-shape array) instead of cleanly skipping. Filtering before extract_stars()
    # ever sees them avoids that edge case entirely rather than working around it.
    half = size // 2 + 2
    in_bounds = (
        (xy[:, 0] >= half) & (xy[:, 0] < data.shape[1] - half) &
        (xy[:, 1] >= half) & (xy[:, 1] < data.shape[0] - half)
    )
    keep = keep & in_bounds

    stars_tbl = sources[keep]
    stars_tbl.sort("flux")
    stars_tbl.reverse()
    stars_tbl = stars_tbl[: min(40, len(stars_tbl))]  # cap for speed
    if len(stars_tbl) < 5:
        return None, None

    nddata_tbl = Table()
    _stx, _sty = _centroid_cols(stars_tbl)
    nddata_tbl["x"] = _stx
    nddata_tbl["y"] = _sty

    from astropy.nddata import NDData

    nddata = NDData(data=data - mean)
    stars = extract_stars(nddata, nddata_tbl, size=size)
    if len(stars) < 5:
        return None, None

    # Issue #75: oversample only when the stars are actually undersampled. isolation_px is
    # 4x the FWHM estimate, so isolation_px < 16 means FWHM < ~4px. On well-sampled stars
    # (M15 data, ~8-9px FWHM by this estimator) a 2x-oversampled model built from ~40 stars
    # came out lumpy, so the fit couldn't settle on one position. Fits started 0.2-0.4px apart
    # landed 1-3.6px apart, and a single frame's flux moved by up to 0.43 mag. Built at 1x, the
    # same fits converged to within 0.01px on most frames and agreed to a few hundredths of a mag.
    oversampling = 2 if isolation_px < 16.0 else 1
    builder = EPSFBuilder(oversampling=oversampling, maxiters=8, progress_bar=False)
    try:
        epsf, _ = builder(stars)
    except ValueError as e:
        # Sparse/faint fields (few isolated, unsaturated calibration stars) can leave gaps
        # in the oversampled model grid that no star's cutout covers — photutils then hits
        # a NaN cell and raises here instead of failing gracefully. Treat it the same as
        # "too few usable stars" rather than letting it crash the whole engine.
        print(f"ePSF build failed ({len(stars)} calibration stars): {e}", file=sys.stderr)
        return None, None
    return epsf, len(stars)


def crop_local(data, cx, cy, pad):
    x0 = int(max(0, cx - pad))
    x1 = int(min(data.shape[1] - 1, cx + pad))
    y0 = int(max(0, cy - pad))
    y1 = int(min(data.shape[0] - 1, cy + pad))
    return data[y0:y1 + 1, x0:x1 + 1], (x0, y0)


def _star_fwhm_px(data, x, y, box, saturation_adu):
    """2nd-moment FWHM of ONE star with its own local background; None if unusable
    (off-frame, saturated, no signal, or an implausible width)."""
    r = box // 2
    ix, iy = int(round(x)), int(round(y))
    rb = max(60, 3 * r)
    if ix - rb < 0 or iy - rb < 0 or ix + rb >= data.shape[1] or iy + rb >= data.shape[0]:
        return None
    if np.nanmax(data[iy - r:iy + r + 1, ix - r:ix + r + 1]) >= saturation_adu:
        return None
    _, med, std = sigma_clipped_stats(data[iy - rb:iy + rb + 1, ix - rb:ix + rb + 1], sigma=3.0)
    f = estimate_fwhm_px(data, med, std, [(x, y)], box=box)
    # estimate_fwhm_px returns 4.0 as its "nothing usable" fallback — re-check validity here
    cut = data[iy - r:iy + r + 1, ix - r:ix + r + 1].astype(float) - med
    if (cut[cut > 0]).sum() <= 0 or not (1.0 < f < box):
        return None
    return f


def frame_anchor_and_fwhm(path, job, fallback_fwhm=None):
    """Issue #75 — for ONE frame: the target's pixel position from that frame's own WCS, and a
    robust FWHM = median over the target and every comp, each measured with its own local
    background. Deliberately the SAME 15px second-moment estimator the engine was tuned on
    (it under-reads broad PSFs, but isolation radius / ePSF size are calibrated to its scale —
    a 'truer' wide-box or Gaussian FWHM, tried on M15 data, roughly doubled the value, starved
    the ePSF of isolated stars and made results noisier). The median over ~11 stars is what
    removes the single-star sensitivity. Returns (xy, fwhm, n_stars)."""
    header, data = read_frame(path)
    wcs = WCS(header)
    target_xy = sky_to_pixel(wcs, job["target"]["ra"], job["target"]["dec"])
    positions = [target_xy] + [sky_to_pixel(wcs, c["ra"], c["dec"]) for c in job["comps"]]
    sat = job.get("saturation_adu", 60000.0)
    vals = []
    for x, y in positions:
        f = _star_fwhm_px(data, x, y, 15, sat)
        if f is not None:
            vals.append(f)
    if vals:
        return target_xy, float(np.median(vals)), len(vals)
    if fallback_fwhm is not None:
        return target_xy, float(fallback_fwhm), 0
    # last resort: the original target-only estimate
    _, med, std = sigma_clipped_stats(
        data[max(0, int(target_xy[1]) - 100):int(target_xy[1]) + 100,
             max(0, int(target_xy[0]) - 100):int(target_xy[0]) + 100], sigma=3.0)
    return target_xy, estimate_fwhm_px(data, med, std, [target_xy]), 1


def fit_box_px(fwhm_px):
    """Odd fitting-box width for a star of this (15px-moment) FWHM: ~2.5 FWHM radius, 7..41px.
    Shared by the fit (fit_one_star) and the ePSF cutout size (epsf_size_px) so the two match."""
    s = int(2 * np.ceil(2.5 * fwhm_px) + 1)
    s = max(7, min(s, 41))
    return s if s % 2 == 1 else s + 1


def epsf_size_px(fwhm_px):
    """ePSF cutout size: a fixed 25px (the 1.5.x value). Issue #75 had scaled it up to the
    fitting box (up to 41px) and capped the fitting box at the model's extent. Re-tested on
    the M15 11/20/2026 set (8 targets): the larger cutout pulls more neighbor light into the
    model and lost frames / raised scatter on 7 of 8 (e.g. V0973 28 -> 80 frames measured,
    V0816 scatter 121 -> 37 mmag, V0829 237 -> 63 mmag with the 25px cutout and no cap).
    The ePSF oversampling change from #75 is kept. fwhm_px is unused but kept for callers."""
    return 25


def _epsf_extent_px(epsf):
    """Width in image pixels covered by an ePSF model (its data is oversampled)."""
    try:
        os_ = np.atleast_1d(epsf.oversampling)
        return int(epsf.data.shape[1] // int(os_[-1]))
    except Exception:
        return 41


def build_shared_epsf(reference_path, anchor_xy_full, fwhm_guess_px, build_radius_px=800, saturation_adu=60000.0):
    """Build ONE ePSF from a generously large region of the reference (first) frame,
    reused fixed across every star and every frame — mirrors VariLab's own aperture path,
    which sizes its aperture once from the reference frame and holds it fixed rather than
    adapting per-frame. Confirmed on real data: rebuilding a fresh ePSF per star per frame
    from a small (~400-500px) local crop — too few calibration stars, too noisy a sample —
    was a real source of flux instability; a single ePSF built from a larger, cleaner
    sample (~40 stars from an 800px-radius region) fixed it."""
    _, data = read_frame(reference_path)

    # A sparse/faint field (fewer isolated, unsaturated calibration stars than the dense
    # fields this radius was tuned on) can leave build_epsf() with too few stars to build a
    # stable model. Widening the search radius before giving up recovers those fields
    # instead of just failing — capped at 3x so this can't balloon into scanning the whole
    # frame on a single bad field.
    epsf, n_stars = None, None
    for radius in (build_radius_px, build_radius_px * 2, build_radius_px * 3):
        crop, (x0, y0) = crop_local(data, anchor_xy_full[0], anchor_xy_full[1], radius)
        mean, median, std = sigma_clipped_stats(crop, sigma=3.0)
        isolation_px = 4.0 * fwhm_guess_px
        epsf, n_stars = build_epsf(crop, median, std, [(anchor_xy_full[0] - x0, anchor_xy_full[1] - y0)],
                                    isolation_px, size=epsf_size_px(fwhm_guess_px),
                                    saturation_adu=saturation_adu)
        if epsf is not None:
            break
        print(f"ePSF build with radius={radius}px yielded too few usable stars — "
              f"{'retrying with a wider radius' if radius < build_radius_px * 3 else 'giving up'}.",
              file=sys.stderr)
    return epsf, n_stars


def fit_one_star(full_data, epsf, primary_xy_full, other_xy_full, fwhm_guess_px, job):
    """Fit ONE star (the target, or one comp) in its own small local crop, against the
    shared ePSF built once by build_shared_epsf() — rather than one shared crop spanning
    the whole comp ensemble. Real comps are often chosen for photometric quality, not
    proximity — this dataset's comps are up to ~480" (~2465px at this frame's 0.195"/px
    scale) from the target, so a single shared crop covering target+all comps balloons to
    nearly the size of the full mosaic and reintroduces the same slowness a small crop was
    meant to fix. Any OTHER target/comp position that happens to land inside THIS star's
    own local crop is still included in the simultaneous group fit (so a genuinely close
    pair is still deblended correctly) — it just isn't assumed for every star by default."""
    pad = max(200, 30 * fwhm_guess_px)
    crop, (x0, y0) = crop_local(full_data, primary_xy_full[0], primary_xy_full[1], pad)

    # Reject a saturated primary star outright — a clipped peak doesn't match the ePSF
    # template (built from unsaturated calibration stars), so a saturated fit's flux is
    # systematically wrong. MAOPhot calls this check "much-needed"; we had none.
    saturation_adu = job["saturation_adu"]
    if is_saturated(full_data, primary_xy_full[0], primary_xy_full[1], saturation_adu):
        return None, None, "saturated"

    # An "other" position accepted right up to the crop's exact edge caused a
    # photutils/astropy cutout bug (an out-of-bounds fit_shape cutout around it triggers
    # an ambiguous-truth-value crash rather than a clean skip — see the overlap_slices
    # monkeypatch above, which fixes the common case but this margin avoids it entirely
    # for the fit's own init positions).
    edge_margin = 25
    local_positions = [(primary_xy_full[0] - x0, primary_xy_full[1] - y0)]
    for ox, oy in other_xy_full:
        lx, ly = ox - x0, oy - y0
        if edge_margin <= lx < crop.shape[1] - edge_margin and edge_margin <= ly < crop.shape[0] - edge_margin:
            local_positions.append((lx, ly))

    mean, median, std = sigma_clipped_stats(crop, sigma=3.0)
    fwhm_px = estimate_fwhm_px(crop, median, std, [local_positions[0]])
    fit_shape = fit_box_px(fwhm_px)
    # The #75 cap (fit box never wider than the ePSF extent) is removed: with the 25px cutout it
    # shrank the box on soft-seeing frames and, in the M15 re-test, cost frames and precision.
    # MAOPhot's own grouping formula (its HelpFile: "critical separation is computed as
    # FWHM/2 + Fitting Width/2 + Min Separation Bias") is more generous than our previous
    # flat 3xFWHM — its docs explicitly warn under-grouping "can lead to poor fits and
    # high qfit values," exactly our symptom. A seeded neighbor position that isn't
    # actually placed in the same fit GROUP as the target still gets fit independently,
    # silently defeating the whole point of seeding it.
    group_radius = max(job["group_radius_mult"] * fwhm_px, fwhm_px / 2 + fit_shape / 2)

    init_tbl = Table()
    init_tbl["x_0"] = [p[0] for p in local_positions]
    init_tbl["y_0"] = [p[1] for p in local_positions]

    grouper = SourceGrouper(min_separation=group_radius)
    # A fixed 5-15px annulus was smaller than this data's own ~8-9px FWHM — meaning the
    # "background" ring sat partly INSIDE the star's own PSF core, sampling real stellar
    # flux as if it were sky and subtracting it out. That bias is proportionally worse
    # for a faint star (a fixed amount of misattributed flux is a bigger fraction of a
    # small signal), which lines up exactly with the low-SNR degradation seen on real
    # data. Scaling the annulus to the fitted FWHM (matching VariLab's own aperture-mode
    # annulus convention, PhotometryService.cs: 3-5x FWHM) keeps it clear of the star's
    # profile regardless of how wide that profile actually is on a given frame.
    # bkg_estimator passed by keyword — photutils 3.0 deprecated passing it positionally
    # (issue #57); keyword form works on every version.
    localbkg = LocalBackground(3.0 * fwhm_px, 5.0 * fwhm_px, bkg_estimator=MMMBackground())
    # A fitted position wandering more than a few FWHM from its WCS-projected starting
    # point is a fit gone wrong, not a legitimate refinement — confirmed on real data:
    # without this bound, fits occasionally diverged to nonsensical positions thousands
    # of pixels outside the crop entirely. Same spirit as VariLab's own centroid-drift
    # guard (PhotometryService.cs, MaxCentroidDriftPx) for the aperture path.
    xy_bound = 3.0 * fwhm_px

    # Always use the iterative, residual-finder-driven fit — not just when a known catalog
    # comp happens to land in this crop. Confirmed on real data (V1786 Cen): a target's own
    # genuine close neighbor is essentially never a Stone-method comp (comps are deliberately
    # chosen to be isolated), so gating deblending on "another catalog position is in-crop"
    # missed exactly the case PSF fitting exists to solve — the neighbor never showed up as
    # an "other" position, so the target's own crop always took the plain single-star path
    # and silently attributed the neighbor's blended flux entirely to the target. The
    # instability that originally motivated gating this off predates several fixes made
    # since (xy_bounds, the FWHM-scaled background annulus, the overlap_slices version-
    # compatibility patch) — re-tested with the iterative path always on and it's stable now.
    residual_finder = DAOStarFinder(fwhm=fwhm_px, threshold=8.0 * std)
    # MAOPhot's HelpFile recommends SLSQP as "useful in crowded fields" — tried it, but
    # confirmed directly on real data that photutils doesn't populate flux_err (returns
    # NaN) for a non-least-squares fitter like SLSQP, since it can't derive a covariance-
    # based error the way TRF's Jacobian does. A NaN error silently defeats the SNR floor
    # (comparisons against NaN are always False, so it wouldn't be caught) and would
    # corrupt VariLab's own SNR-based weighting downstream. Reverted to the default
    # least-squares fitter — explicit now rather than implicit, but not SLSQP.
    # maxiters set explicitly rather than left at IterativePSFPhotometry's own default,
    # so a busier multi-neighbor group gets enough passes to actually converge.
    # photutils 3.0 renamed this keyword 'localbkg_estimator' -> 'local_bkg_estimator' and
    # deprecated the old name (issue #57). Prefer the new name (no deprecation warning; works on
    # 3.x and a future 4.x that drops the old name), and fall back to the old name so the engine
    # still runs against a pre-3.0 photutils that only accepts it.
    psf_kwargs = dict(
        psf_model=epsf,
        fit_shape=fit_shape,
        finder=residual_finder,
        grouper=grouper,
        aperture_radius=fwhm_px,
        xy_bounds=xy_bound,
        maxiters=5,
        mode="new",
    )
    try:
        photometry = IterativePSFPhotometry(local_bkg_estimator=localbkg, **psf_kwargs)
    except TypeError:
        photometry = IterativePSFPhotometry(localbkg_estimator=localbkg, **psf_kwargs)

    result = photometry(crop - median, init_params=init_tbl)
    if result is None or len(result) == 0:
        return None, fwhm_px, "PSF fit produced no results"

    fx, fy = np.array(result["x_fit"]), np.array(result["y_fit"])
    px, py = local_positions[0]
    d = np.hypot(fx - px, fy - py)
    i = int(np.argmin(d))
    if d[i] > fwhm_px * 2:
        return None, fwhm_px, "fit did not converge near expected position"

    # Reject on photutils' own "possible non-convergence" flag (bit 8) — confirmed as the
    # real driver of an amplitude-inflating failure mode on V1786 Cen, a target with a
    # genuine close (4.4"), bright (2.2 mag) neighbor: the simultaneous/joint fit doesn't
    # reliably converge to the right target/neighbor flux split on every single frame, and
    # when it doesn't, the target's flux comes back systematically too bright — 567 of these
    # warnings fired across one 283-frame run. The SNR floor above doesn't catch this (these
    # fits report normal-looking SNR, they're just wrong), so it needs its own explicit check.
    if "flags" in result.colnames:
        flags = int(result["flags"][i])
        if flags & 8:
            return None, fwhm_px, f"possible fit non-convergence (flags={flags})"

    # Reject on qfit (sum of abs. fit residuals / fitted flux; 0 = perfect fit) — this is
    # the metric MAOPhot's own "Max qfit" setting is built around specifically because
    # `flags` alone misses fits that "succeed" numerically but don't actually match the
    # data (confirmed directly on V1786 Cen: the bad frame's target fit had flags=0 but
    # qfit=3.55, visibly elevated against neighboring sources' qfit~1-2 in the same group).
    if "qfit" in result.colnames:
        qfit = float(result["qfit"][i])
        max_qfit = job["max_qfit"]
        if qfit > max_qfit:
            return None, fwhm_px, f"qfit too high ({qfit:.2f} > {max_qfit})"

    flux = float(result["flux_fit"][i])
    flux_err = float(result["flux_err"][i]) if "flux_err" in result.colnames else None

    # Reject outright rather than return a low-confidence value — confirmed on real data
    # (V1655 Cen near its faint pulsation minimum): below a certain SNR, the PSF fit
    # doesn't just get noisier, it can converge to a confidently-wrong, extreme flux value
    # (SNR ~3-15 frames measured a target 4-50x fainter than a normal, high-SNR frame,
    # despite a normal-looking WCS position and no crash). A fixed aperture degrades more
    # gracefully at low SNR than a PSF fit does, which is exactly why this needs an
    # explicit floor here rather than trusting the fit's own error bar to self-regulate —
    # the error bar DID grow for these points, it just didn't grow enough to flag how
    # wrong the central value was.
    min_snr = job.get("min_snr", 5.0)
    if flux_err is None or flux_err <= 0 or flux / flux_err < min_snr:
        return None, fwhm_px, f"SNR below floor ({min_snr})"

    apcorr = aperture_correction_ratio(photometry, crop - median, result, i, epsf, flux, fwhm_px)
    return (flux, flux_err, apcorr), fwhm_px, None


# Issue #76: aperture-correction radius, in multiples of the star's FWHM estimate. 1.7x is the
# same multiplier VariLab's Aperture mode uses. Tuned on M15 (10 comps vs catalog V, C9
# excluded): 1.25x rms 0.035, 1.5x 0.030, 1.7x 0.033 with the smallest brightness trend,
# 2.0x 0.048, 2.5x 0.073, 3.0x 0.108. Uncorrected PSF was 0.072, Aperture 0.029. Larger radii
# take in more crowded background, plus unfit faint neighbors, and over-correct.
APCORR_RADIUS_FWHM = 1.7


def aperture_correction_ratio(photometry, data, result, i, epsf, psf_flux, fwhm_px):
    """Issue #76 — (aperture flux / PSF flux) for fitted source i, measured with every OTHER fitted
    source subtracted. One shared ePSF can't follow star shape changes across the frame; a star
    wider than the template leaves flux outside the fit and reads too faint, a narrower one too
    bright (M15: per-comp PSF-minus-Aperture tracked each star's own width, +0.22 to -0.06 mag).
    This ratio measures that mismatch per star; main() applies each star's median ratio over the
    run as a constant factor, so the PSF fit's frame-to-frame precision is kept. Returns None if
    it can't be measured."""
    try:
        from photutils.aperture import CircularAperture, aperture_photometry
        ext = _epsf_extent_px(epsf)
        shape = (ext, ext) if ext % 2 == 1 else (ext - 1, ext - 1)
        resid = photometry.make_residual_image(data, psf_shape=shape)
        x, y = float(result["x_fit"][i]), float(result["y_fit"][i])
        r = APCORR_RADIUS_FWHM * fwhm_px
        if x - r < 0 or y - r < 0 or x + r >= data.shape[1] or y + r >= data.shape[0]:
            return None
        # put this star's own fitted model back on the residual -> the star alone, neighbors removed
        star = copy.deepcopy(epsf)
        star.x_0 = x
        star.y_0 = y
        star.flux = psf_flux
        h = int(np.ceil(r)) + 1
        ix, iy = int(round(x)), int(round(y))
        yy, xx = np.mgrid[iy - h:iy + h + 1, ix - h:ix + h + 1]
        img = resid[iy - h:iy + h + 1, ix - h:ix + h + 1] + star(xx, yy)
        bkg = float(result["local_bkg"][i]) if "local_bkg" in result.colnames else 0.0
        ap = CircularAperture((x - (ix - h), y - (iy - h)), r)
        ap_flux = float(aperture_photometry(img - bkg, ap, method="exact")["aperture_sum"][0])
        ratio = ap_flux / psf_flux
        return ratio if np.isfinite(ratio) and 0.3 < ratio < 3.0 else None
    except Exception as ex:
        print(f"aperture correction failed: {ex}", file=sys.stderr)
        return None


# Per-worker-process state for the ProcessPoolExecutor pool below. Set once per worker via
# _init_worker (its initializer), not passed as a per-task argument, so the shared epsf/job
# aren't re-pickled on every single frame — only once per worker process at pool startup.
_WORKER_STATE = {}


def _init_worker(job, epsfs, fwhm_guess_px, target_neighbors_radec):
    _WORKER_STATE["job"] = job
    _WORKER_STATE["epsfs"] = epsfs   # list of ePSFs, one per time-block (index 0 = global/fallback)
    _WORKER_STATE["fwhm_guess_px"] = fwhm_guess_px
    _WORKER_STATE["target_neighbors_radec"] = target_neighbors_radec


def _run_frame_worker(path, block_idx=0):
    epsfs = _WORKER_STATE["epsfs"]
    epsf = epsfs[block_idx] if 0 <= block_idx < len(epsfs) else epsfs[0]
    return run_frame(
        path,
        _WORKER_STATE["job"],
        epsf,
        _WORKER_STATE["fwhm_guess_px"],
        _WORKER_STATE["target_neighbors_radec"],
    )


def run_frame(path, job, epsf, fwhm_guess_px, target_neighbors_radec=()):
    header, full_data = read_frame(path)

    wcs = WCS(header)
    target_xy_full = sky_to_pixel(wcs, job["target"]["ra"], job["target"]["dec"])
    comp_xy_full = [sky_to_pixel(wcs, c["ra"], c["dec"]) for c in job["comps"]]
    # Known real neighbor(s) of the TARGET specifically (from a one-time Gaia lookup in
    # main(), not the comp list) — projected fresh per frame, same as target/comps, and
    # always included as "other" positions for the target's own fit below so a genuine
    # close companion gets deblended deterministically every frame, not only on the
    # frames where the residual-finder happens to rediscover it on its own.
    neighbor_xy_full = [sky_to_pixel(wcs, ra, dec) for ra, dec in target_neighbors_radec]
    all_xy_full = [target_xy_full] + comp_xy_full
    labels = [job["target"].get("label", "Target")] + [c.get("label", f"C{i+1}") for i, c in enumerate(job["comps"])]

    # "file" and each star's "<label>_note" (why it could not be measured on this frame) let the
    # app show the frame name and the real reason instead of a generic "not measurable".
    out = {"file": Path(path).name, "jd": get_jd(header), "airmass": header.get("AIRMASS")}
    fwhms = []
    any_ok = False
    for i, label in enumerate(labels):
        primary = all_xy_full[i]
        others = [xy for j, xy in enumerate(all_xy_full) if j != i]
        if i == 0:  # the target
            others = others + neighbor_xy_full
        res, fwhm_px, err = fit_one_star(full_data, epsf, primary, others, fwhm_guess_px, job)
        if fwhm_px:
            fwhms.append(fwhm_px)
        if res is None:
            out[f"{label}_flux"] = None
            out[f"{label}_flux_err"] = None
            out[f"{label}_apcorr"] = None
            # no commas: the app splits this CSV on commas
            out[f"{label}_note"] = (err or "not measured").replace(",", ";")
            continue
        flux, flux_err, apcorr = res
        out[f"{label}_flux"] = flux
        out[f"{label}_flux_err"] = flux_err
        out[f"{label}_apcorr"] = apcorr
        out[f"{label}_note"] = ""
        any_ok = True

    if not any_ok:
        return None, "no star in this frame could be fit"
    out["fwhm_px"] = float(np.median(fwhms)) if fwhms else None
    return out, None


def _terminate_child_processes():
    """Force-terminate any surviving worker processes (issue #60).

    ProcessPoolExecutor's own shutdown normally reaps its workers, but on a hard failure
    (BrokenProcessPool, an exception mid-run, or the interpreter tearing down) a worker can be
    left alive. Orphaned workers each retain numpy/OpenBLAS/astropy and pile up across repeated
    runs until system commit memory is exhausted (which then breaks "several targets" at once).
    This sweeps multiprocessing's child registry — which the pool's workers are part of — and
    terminates, then kills, anything still running. Best-effort; never raises.
    """
    try:
        import multiprocessing
        children = multiprocessing.active_children()
        for p in children:
            try:
                p.terminate()
            except Exception:
                pass
        for p in children:
            try:
                p.join(timeout=2)
                if p.is_alive():
                    p.kill()
            except Exception:
                pass
    except Exception:
        pass


def main():
    if len(sys.argv) != 2:
        print("usage: python psf_engine.py job.json", file=sys.stderr)
        sys.exit(2)

    job = load_job(sys.argv[1])
    files = list_fits(job["input_dir"], job.get("exclude_files"))
    if not files:
        print("no FITS files found in input_dir", file=sys.stderr)
        sys.exit(1)

    labels = [job["target"].get("label", "Target")] + [c.get("label", f"C{i+1}") for i, c in enumerate(job["comps"])]
    fieldnames = ["file", "jd", "airmass", "fwhm_px"]
    for label in labels:
        fieldnames += [f"{label}_flux", f"{label}_flux_err", f"{label}_apcorr", f"{label}_note"]

    # Prefer neighbors the C# comp-star step already found (it queried Gaia there) — passed in
    # job["target_neighbors"] — and skip our own lookup entirely. That re-query hits ESA's Gaia
    # TAP server, which is slow and flaky (it once stalled a whole run ~21 min before the timeout
    # in find_target_neighbors was added), and it's redundant: comp selection already has the data.
    # Only fall back to our own (now timeout-bounded) lookup when the key is absent — e.g. the
    # comp step's Gaia query didn't run, or an older caller that doesn't supply it.
    if "target_neighbors" in job:
        target_neighbors = [(float(n["ra"]), float(n["dec"])) for n in job["target_neighbors"]]
        if target_neighbors:
            log(f"Using {len(target_neighbors)} known neighbor(s) from comp-star selection "
                f"(Gaia already queried there) — will always be fit simultaneously with the target.")
        else:
            log("Comp-star selection found no close neighbor — target will be fit as an isolated star.")
    else:
        log("Checking for a known close neighbor of the target (Gaia cone search)...")
        target_neighbors = find_target_neighbors(
            job["target"]["ra"], job["target"]["dec"], job["neighbor_search_radius_arcsec"])
        if target_neighbors:
            log(f"Found {len(target_neighbors)} neighbor(s) within "
                f"{job['neighbor_search_radius_arcsec']}\" of the target — will always be "
                f"fit simultaneously with it.")
        else:
            log("No neighbor found — target will be fit as an isolated star.")

    # A rough FWHM estimate on the reference frame, just to size the ePSF-building crop
    # and its isolation threshold — refined per-star/per-frame later regardless.
    # Issue #75: measured from the target AND every comp (median), not the target alone — a
    # single-star, pixel-snapped estimate swung with sub-pixel changes in the target position
    # and moved PSF magnitudes by up to ~0.3 mag.
    target_xy_ref, fwhm_guess_px, n_fwhm = frame_anchor_and_fwhm(files[0], job)
    log(f"Initial FWHM estimate: {fwhm_guess_px:.2f}px (median of {n_fwhm} star(s))")

    log("Building shared ePSF from reference frame...")
    epsf, n_epsf_stars = build_shared_epsf(files[0], target_xy_ref, fwhm_guess_px,
                                            saturation_adu=job["saturation_adu"])
    if epsf is None:
        print("Could not build a shared ePSF from the reference frame", file=sys.stderr)
        sys.exit(1)
    log(f"Global ePSF built from {n_epsf_stars} stars (fallback / single-static model).")

    # Crowded-field improvement: optionally rebuild the ePSF periodically across the run rather
    # than using one static model for every frame. A static ePSF cannot track frame-to-frame
    # seeing/focus changes, so it mis-fits (and mis-deblends close neighbors of) the target as
    # conditions drift — the main reason PSF Fit can be noisier than Aperture on crowded/blended
    # targets. Frames are processed in chronological (filename) order; each contiguous block of
    # `epsf_rebuild_interval` frames gets its own ePSF built from that block's middle frame.
    # Issue #75: frames are individually plate-solved, NOT on a common pixel grid (the target
    # drifted ~110 px across one M15 night), so each block's build is anchored on the target's
    # position projected through THAT frame's own WCS, with an FWHM measured on that frame —
    # reusing frame 1's pixel anchor put the target-exclusion zone in the wrong place.
    # interval <= 0 keeps a single static ePSF.
    interval = int(job.get("epsf_rebuild_interval", 0) or 0)
    block_epsfs = [epsf]                       # index 0 = global fallback / single-static case
    block_of = {p.name: 0 for p in files}
    if interval > 0 and len(files) > interval:
        n_blocks = (len(files) + interval - 1) // interval
        log(f"Periodic ePSF: rebuilding every {interval} frames -> {n_blocks} block(s).")
        block_epsfs = []
        for b in range(n_blocks):
            block = files[b * interval:(b + 1) * interval]
            rep = block[len(block) // 2]
            rep_xy, rep_fwhm, _ = frame_anchor_and_fwhm(rep, job, fallback_fwhm=fwhm_guess_px)
            be, bn = build_shared_epsf(rep, rep_xy, rep_fwhm,
                                       saturation_adu=job["saturation_adu"])
            if be is None:
                be, bn = epsf, n_epsf_stars    # this block couldn't build one -> use the global model
                log(f"  block {b + 1}/{n_blocks}: build failed on {rep.name} -> using global ePSF")
            else:
                log(f"  block {b + 1}/{n_blocks}: ePSF from {rep.name} ({bn} stars, FWHM {rep_fwhm:.2f}px, "
                    f"target at x={rep_xy[0]:.0f} y={rep_xy[1]:.0f})")
            block_epsfs.append(be)
        for idx, p in enumerate(files):
            block_of[p.name] = min(idx // interval, len(block_epsfs) - 1)
    else:
        log("Periodic ePSF disabled — single static ePSF reused for every frame.")

    import csv

    # Resumable: writes each frame's row immediately (flushed) rather than buffering
    # everything in memory until the very end, and tracks which frames were already
    # attempted in a sidecar ".progress" file — confirmed necessary on real data, this
    # run (always-iterative fitting, now with a multi-neighbor group for some targets)
    # got killed by a background-task time limit partway through more than once, and
    # restarting from scratch every time wasted the work already done. Re-running the
    # same job.json now picks up where it left off instead.
    out_path = Path(job["output_csv"])
    out_path.parent.mkdir(parents=True, exist_ok=True)
    progress_path = out_path.with_name(out_path.name + ".progress")
    # Issue #76: per-frame rows (raw PSF fluxes + each star's aperture-correction ratio) go to a
    # ".raw" sidecar as before (resumable); the corrected CSV the app reads is written from it
    # once every frame is done, because the correction is each star's median over the whole run.
    raw_path = out_path.with_name(out_path.name + ".raw")

    done_files = set()
    if progress_path.exists():
        done_files = set(progress_path.read_text(encoding="utf-8").splitlines())
        log(f"Resuming: {len(done_files)} frame(s) already attempted in a previous run.")

    write_header = not raw_path.exists() or raw_path.stat().st_size == 0
    csv_f = open(raw_path, "a", newline="", encoding="utf-8")
    writer = csv.DictWriter(csv_f, fieldnames=fieldnames)
    if write_header:
        writer.writeheader()
    progress_f = open(progress_path, "a", encoding="utf-8")

    n_written = 0
    n_skipped_resume = 0
    pending = [p for p in files if p.name not in done_files]
    n_skipped_resume = len(files) - len(pending)

    # Each frame is fit independently against the one shared, already-built ePSF — same
    # independence property the C# Aperture path relies on for its own parallelization —
    # so this was previously the single biggest reason a PSF Fit run only ever used one core
    # regardless of machine size. Real parallelism needs processes here, not threads: this is
    # CPU-bound numpy/photutils work, which the GIL would serialize under threads anyway.
    # epsf/job/fwhm_guess_px/target_neighbors are sent to each worker once via the pool
    # initializer (module-level _WORKER_STATE) rather than re-pickled on every single frame.
    # Capped well below core count by default, matching the same choice (and the same reasoning)
    # made in PhotometryService.cs's Aperture-mode parallelization: measured directly on real data
    # (20 frames), 4 workers finished in the same wall time as (cpu_count() or 1) - 1 = 23 workers
    # (17.3s vs 17.1s) — no throughput benefit from the higher count here, just 23 concurrent
    # Python processes each independently loading astropy/photutils/numpy for no payoff on THAT
    # machine/storage. Issue #47 — now a user setting (Tools -> Settings -> Performance, default
    # 4) rather than hardcoded, since disk medium and core count vary a lot across machines;
    # max_parallel_workers <= 0 (unset / older job.json) falls back to the original default.
    configured = int(job.get("max_parallel_workers", 0) or 0)
    n_workers = max(1, min(configured, os.cpu_count() or 1)) if configured > 0 \
        else min(4, max(1, (os.cpu_count() or 1) - 1))
    log(f"Running {len(pending)} frame(s) across {n_workers} worker process(es) "
        f"({n_skipped_resume} already done from a previous run)...")

    # Issue #60: create the pool explicitly and tear it down in a finally so a failed or
    # crashing run can NEVER leave orphaned worker processes behind. Left running, those workers
    # (each holding numpy/OpenBLAS/astropy) accumulate across repeated runs and exhaust system
    # commit memory, which then breaks "several targets" at once.
    #
    # Issue #77: workers are recycled by running the frames in CHUNKS, each with a fresh pool that
    # is fully shut down before the next starts, so a long run's per-worker memory growth stays
    # bounded. This replaces ProcessPoolExecutor(max_tasks_per_child=50), which deadlocks on
    # Python 3.13 (Windows) the moment the first worker is replaced: a 447-frame NGC 5139 run
    # with 4 workers hung forever at exactly frame 200 (4 x 50), and a 60-task toy pool with
    # max_tasks_per_child=5 reproduces the hang every time (same pool without it: 0.8 s).
    FRAMES_PER_WORKER_PER_POOL = 50
    chunk_size = n_workers * FRAMES_PER_WORKER_PER_POOL
    completed = 0
    try:
        for start in range(0, len(pending), chunk_size):
            chunk = pending[start:start + chunk_size]
            executor = ProcessPoolExecutor(
                max_workers=n_workers,
                initializer=_init_worker,
                initargs=(job, block_epsfs, fwhm_guess_px, target_neighbors),
            )
            try:
                futures = {executor.submit(_run_frame_worker, path, block_of[path.name]): path for path in chunk}
                for future in as_completed(futures):
                    path = futures[future]
                    completed += 1
                    try:
                        row, err = future.result()
                    except Exception as ex:
                        import traceback

                        traceback.print_exc()
                        row, err = None, f"exception: {ex}"

                    log(f"Frame {completed}/{len(pending)}: {path.name}")
                    progress_f.write(path.name + "\n")
                    progress_f.flush()

                    if row is None:
                        log(f"  skipped: {err}")
                        continue
                    writer.writerow(row)
                    csv_f.flush()
                    n_written += 1
                # Normal end of a chunk: every future is done, so a waiting shutdown returns
                # promptly and the workers exit before the next chunk's pool starts.
                executor.shutdown(wait=True)
            finally:
                # wait=False + cancel_futures so a wedged worker can't make cleanup itself hang;
                # then a belt-and-suspenders sweep force-terminates any worker still alive.
                executor.shutdown(wait=False, cancel_futures=True)
                _terminate_child_processes()
    finally:
        csv_f.close()
        progress_f.close()

    write_corrected_csv(raw_path, out_path, labels, fieldnames)
    log(f"Done: wrote {n_written} new row(s) this run "
        f"({n_skipped_resume} already done from a previous run) to {out_path}")


def write_corrected_csv(raw_path, out_path, labels, fieldnames):
    """Issue #76 — apply each star's aperture correction (its median aperture/PSF flux ratio over
    the run) to its flux and flux error, and write the CSV the app reads. A constant per star, so
    the light curve's frame-to-frame shape is untouched; only each star's absolute level moves.
    A star with no measurable ratio gets the median of the other stars' factors (NOT 1.0 - every
    ratio also carries the shared template's own enclosed-flux fraction, so 1.0 would offset it)."""
    import csv
    with open(raw_path, newline="", encoding="utf-8") as f:
        rows = list(csv.DictReader(f))

    def num(v):
        try:
            x = float(v)
            return x if np.isfinite(x) else None
        except (TypeError, ValueError):
            return None

    factors = {}
    for label in labels:
        vals = [num(r.get(f"{label}_apcorr")) for r in rows]
        vals = [v for v in vals if v is not None]
        factors[label] = float(np.median(vals)) if len(vals) >= 3 else None
    # The TARGET always gets the comps' median factor, never its own. Its own ratio is unreliable:
    # the 1.7xFWHM aperture around a target in a crowded field takes in unfit faint stars and a
    # crowded local sky, and on NGC 5139 2024-07-02 the target's own factor read +0.43 mag (V1606)
    # and +0.25 mag (V1691) too faint, and -0.09 mag on uncrowded V1546. With the comps' median the
    # target levels matched the 1.5.5 engine (same frames and comps: 15.041 vs 15.036, 14.459 vs
    # 14.462, 14.982 vs 14.870). The comps (isolated by selection) keep their own factors.
    target_label, comp_labels = labels[0], labels[1:]
    target_own = factors[target_label]
    known = [factors[lab] for lab in comp_labels if factors[lab] is not None]
    fallback = float(np.median(known)) if known else (target_own if target_own is not None else 1.0)
    for label in comp_labels:
        if factors[label] is None:
            factors[label] = fallback
            log(f"Aperture correction: {label} not measurable - using the comps' median factor")
    factors[target_label] = fallback
    if target_own is not None:
        log(f"Aperture correction: the target uses the comps' median factor (its own would have been "
            f"{-2.5 * np.log10(target_own / fallback):+.3f} mag)")
    ref = float(np.median(list(factors.values())))
    log("Aperture correction (#76), relative to the ensemble median: " +
        ", ".join(f"{lab} {-2.5 * np.log10(factors[lab] / ref):+.3f} mag" for lab in labels))

    with open(out_path, "w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=fieldnames)
        w.writeheader()
        for r in rows:
            o = dict(r)
            for label in labels:
                for col in (f"{label}_flux", f"{label}_flux_err"):
                    v = num(r.get(col))
                    o[col] = "" if v is None else v * factors[label]
                o[f"{label}_apcorr"] = factors[label]
            w.writerow(o)


if __name__ == "__main__":
    # Issue #60: a final safety net — even if main() raises before its own finally can run
    # (or a helper spawns children outside the pool), reap any lingering workers on the way out
    # so the process never exits leaving orphans behind.
    try:
        main()
    finally:
        _terminate_child_processes()
