# Brush / Pen / Eraser tools — spec (user request 10/12/2026)

Add three tools to LabelDesk (WPF .NET 8, existing code in src/LabelDesk).
CRITICAL user requirement: Brush (paint) and Pen (draw) output POLYGON
annotations only — take the contour/boundary of the painted/drawn region.
Do NOT store a raster mask as the annotation. Exports (YOLO/Labelme/COCO)
must keep working unchanged because result is AnnotationKind.Polygon.

## Tools
- CanvasTool: add Brush, Pen, Eraser.
- Brush: drag paints a round brush stroke into a temporary mask over the
  image; show painted region semi-transparent in current class color.
  On mouse-up (or Enter / double-click if you keep mask across strokes —
  prefer: mask accumulates across strokes until commit), extract outer
  contour(s) -> simplified polygon(s) -> create Polygon annotation(s)
  via existing AnnotationCreated flow (so undo/autosave/label list work).
  Simplest robust UX: each stroke end commits. But eraser must be able to
  erase part of painted region BEFORE commit, so accumulate mask and
  commit on Enter, double-click, tool switch, or a "Chốt polygon" button.
  Esc cancels mask. Document choice in code/README.
- Pen: freehand draw a closed-ish outline stroke (thin line following
  mouse); on release, close the path and use its boundary as polygon
  (simplify points). If path self-intersects, still produce a usable
  polygon (e.g. rasterize filled path to mask then contour, same pipeline
  as brush). Reuse same contour pipeline.
- Eraser: drag erases from the in-progress brush mask (round eraser,
  adjustable size). If no mask in progress and user drags over an existing
  Polygon annotation, erase that area from the polygon: rasterize polygon
  to mask, subtract eraser strokes, re-extract contour, replace points
  (via AnnotationEditStarted/AnnotationModified so undo works); if region
  splits into multiple contours create extra polygon annotations; if fully
  erased, remove annotation through existing flow if feasible, else leave
  and note it. Keep this safe: only polygons, not rect/obb/line/point.

## Contour pipeline (pure, testable)
- Put mask->polygon logic in Services/ (e.g. MaskPolygonService.cs) with
  NO WPF dependency if possible (use OpenCvSharp Mat / Cv2.FindContours +
  ApproxPolyDP, already a dependency) so it can be unit-tested headless.
- Input: binary mask (byte[] or Mat) + image size + simplify epsilon
  (relative to perimeter, e.g. 0.002-0.01, adjustable or fixed sensible).
- Output: list of polygons (List<ImagePoint> in image coordinates),
  filter tiny contours (area < ~30 px), cap point count sensibly.
- Holes: ignore inner holes (outer contour only) — note in README.

## UI / UX (match existing style, Vietnamese labels like rest of app)
- Tool rail buttons Brush/Pen/Eraser with icons consistent with existing
  buttons, tooltips with shortcut.
- Shortcuts: B = Brush, N = Pen (P already Polygon), E = Eraser.
  [ / ] decrease/increase brush & eraser size. Update ShortcutsDialog.
- Brush/eraser size slider + numeric display somewhere sensible (tool
  options area); size in image pixels, range ~2..200, default ~24.
  Show brush cursor circle preview at mouse position sized to brush.
- Semi-transparent fill of in-progress mask in class color; eraser shows
  circle outline.
- Status bar hint text when tool active (how to commit/cancel).

## Constraints
- Do not break existing tools/exports/undo/redo/autosave.
- Build must pass: dotnet build -c Release (EnableWindowsTargeting on
  Linux). Fix all errors/warnings you introduce.
- Update README feature list + shortcuts.
- Keep changes scoped; list files changed in your final summary.
