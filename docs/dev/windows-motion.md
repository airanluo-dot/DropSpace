# Windows motion and material ownership

## Display callbacks

`DropSpace.Rendering.CompositionFrames` shares the XAML rendering event on
each UI thread. Consumers take no event arguments. The native subscription
uses the `ICompositionTargetStatics` interface in Microsoft.UI.Xaml.winmd.
The projected event remains available if direct registration fails.
Releasing the last listener removes the native callback. A queued callback
for the old subscription has an empty listener list. Diagnostics that need
their own independent observation still use the public XAML event.

## The Island

`IslandExperienceCoordinator` selects the current presentation. `OverlayMotionController`
advances damped springs over the measured interval, sharing the transfer coefficients for
channels with the same profile. Visible targets align to the native resting pixels
before integration. Only a fully settled capsule starts expansion with an
initial velocity. Retargeting preserves each channel's current value and velocity.
`OverlayFramePacer` admits at most one update per display deadline. A capture callback can
advance a due pose before drawing. Without a fresh capture the composition callback still
drives the shape. Reduced motion applies the settled pose in the current dispatcher turn.

`OverlayFrameGeometry` resolves the client rectangle once in physical pixels. The native
window region, glow, material and XAML transform use that rectangle. The native region is
also the interaction boundary. The compact button fills the shrinking silhouette while
its inner view keeps the content centered. The compact press scale is local to that view.
A flyout or submenu owns the frontmost position until it closes.

- Liquid Glass uses a stationary panel covering the normal expanded bounds. An
  outlying pose grows it to the full client for that layout. The viewport starts at
  the region's physical offset within the panel. Add the panel and client origins
  when mapping back to the captured monitor. Use the exact padded sampling
  dimensions for each texture. During motion, use the fixed panel as its domain
  and restrict copies and shading to the required rectangle. At rest only the
  current footprint needs storage. Rescaling UVs for a larger backing texture
  can introduce a one-level color error along the lens. Stretching a smaller
  swap-chain source can magnify the wrong part of the desktop.
- Partial presents supply the union of old and new bounds, including transparent
  pixels uncovered by a contraction. A resized buffer needs a clear when the glass
  covers only part of it. The two 25-tap blur passes can serve a whole morph over a
  stationary source. For subsequent captures with identical sampling bounds and blur,
  a compute shader reduces exact texel comparisons to one flag. A nonblocking read
  sees only that flag. A moving outline can use a GPU predicate directly instead.
  Identical output at the same pose needs no present. New geometry supersedes pending
  comparisons. During sustained changes the renderer backs off only the equality test,
  for up to half a second, and draws new images directly.
- The live capture keeps the Island excluded and releases its leases on hide or monitor
  change. The free-threaded pool has three buffers. Its reader transfers one owned native
  frame to the latest slot, then to the UI. Dispose the texture before closing and releasing
  its frame. The pool can recycle a texture's native address. Compare the managed texture
  identity for the current lease.
  Failures keep the existing Acrylic, solid and accessibility fallbacks.
- Acrylic uses the existing 64 by 64 subpixel lattice. Mirrored pairs share their local
  geometry. Most size changes update just the group offsets and solid spans. A
  composition commit can pair a new mask with the preceding XAML extent. Keep
  the mask in physical pixels with `CompositionStretch.None`. Pin the top center
  or the taskbar anchor through the
  [surface brush transformation](https://learn.microsoft.com/en-us/uwp/api/windows.ui.composition.compositionsurfacebrush)
  using the frame's DPI and surface scale. The XAML outline guards the handoff.
  Its clearance grows with radius to leave room for the partial coverage
  of large corners. The mask owns antialiasing and the three-sample shutter.

## Content

- The resolved taskbar anchor owns the collapse chevron and its outward file
  disclosure counterpart. Change their existing vector keys only when this edge
  changes. Floating and unavailable taskbar slots use the top anchor. Search
  Back, timed lyric previews and the two page rails keep their own meanings.
- Island search is a layer over the four pages. `IslandPageTransition` tracks
  its depth independently of page position on the existing frame subscription.
  The page recedes slightly as search opens about the magnifier. The two ink
  curves keep text from competing at crossover. On reversal preserve depth and
  velocity, transfer input immediately and focus only the incoming controls.
  Reduced motion and opening directly from the capsule set depth immediately.
  A successful copy keeps search visible through physical collapse. Opening,
  reversing and closing search each retire their media, widget and focus work.
- An icon press takes a fraction of the remaining scale change on the first
  frame and eases through the rest. Release, pointer exit, and disable replace
  the animation at its current value. A short mouse press must visibly register
  before release. Observing IsPressed or the later page switch is insufficient.
- Main-window paging, validation and batch actions keep the full accepted query. The
  ListView normally receives visible rows. Keep at most 16 additional row slots
  across the current query. Short, complete batches can fold in place. Batches
  of 17–64 can claim remaining slots on expansion. Larger batches keep only
  the header while folded. Collapse the entire native container for a retained
  hidden row, remove it from selection, and clear its visibility binding when
  recycling. Folded file rows request their storage assets when revealed.
  Display each header before its members in drop order, retaining database
  cursor order under that projection. A single filtered member has no disclosure.
  A group action still addresses every stored member. Only incomplete groups
  showing exclusively pinned members need the extra indexed pin-state check.
  Search results replace a page with one collection reset. Passive
  changes retain the existing card identity where possible. Island retrieval keeps
  native drag and IME composition edits frozen until the interaction ends.
  Start the first database read alongside retiring the outgoing collection.
  The old selection and cursor expire before yielding. Leave the count blank
  while an empty first page is unconfirmed, then show zero only for a confirmed
  empty result.
- On explicit file drop, some Windows sources project only 16 storage items. Both
  windows accept a longer native file list only if all 16 paths agree in order.
  Read one beyond the import limit so the normal admission check still sees overflow.
  A continuing drag can retain its admitted visual hint through a WinUI child change.
  A fresh enter and the actual drop independently inspect the payload.
- Music keeps one set of cover, title, controls and lyrics elements. The title moves
  around the artwork's lower corner. A held lyrics toggle can arrange the hidden
  scroll viewer after the press frame. Check the current native button state
  when that callback runs. Cancellation collapses the transparent panel, while
  the normal click alone selects the page. Transparent text stays outside
  pointer and keyboard navigation. Keep the reading column at its final wrap width
  while revealing it, and apply the moving edge to the existing row masks. Minimize
  and hide stop background rendering and release presentation ownership.
  Use the displayed row transform for focus and edge masks. The arranged
  offset can lead the rendered text during inertial scroll or live resize.
  The cover keeps one rectangle clip bound to its actual visual size.
  The animated background computes the region that every pose of its opaque
  mesh covers, retaining a guarded underlay wherever the grid can expose it.
- Settings columns keep their width limit inside a full-width scroll viewport.
  Quick action choices share labels with separate native selection containers.
  Entering an editor installs its composition and commit handlers. There is no
  visual-tree traversal on page load. Placement fields keep their own Enter key.
  The settings pane swaps its content immediately and animates the persistent
  host from 92% opacity and a 3 DIP offset. A full fade left the pane empty
  for several displayed frames when a second selection arrived early.
  The outer grid chooses the navigation mode before measuring its native
  NavigationView child. Waiting for Loaded or SizeChanged can paint a frame
  with the title in place but the sidebar absent and the content shifted.
  Reattaching the host on resize must not replay the first entrance.
- Owned dialogs inherit the window's explicit appearance on presentation,
  after any earlier dialog on that root has closed.

## Manual checks

Use a fresh output path for each `--beta-ui-diagnostics --beta-ui-scenario island-edges
--beta-ui-output <absolute-path>` run. Compare the first displayed chevron and
both arms at each simulated edge with the desktop captures on the actual display.
Also exercise Back during entry, type immediately after reopening, test a physical
IME, copy, and confirm that the prior app regains focus. Test a real shell move,
mixed DPI and monitor reconnection separately from synthetic slots.

Run related scenarios only when changing these paths. Use a fresh output directory
and an isolated Release preview on a local interactive desktop.

```powershell
./scripts/Measure-LiquidGlass.ps1 -Executable ./artifacts/release/DropSpace.exe -OutputDirectory .local/glass-review -Tier Ultra -Samples 1 -CheckProjection -CheckMovement -CheckLifecycle
```

Run the same check with `-Scale 2` over a detailed backdrop to exercise
fractional edge samples on a large lens. Even a one-level channel difference
must fail the full-copy comparison before presentation. A presenter
transform can pass that comparison while visibly scaling a corner across the whole
surface. `-CheckProjection` therefore uses a second, clear, empty Island session with
a colored target. It measures the visible target, freezes the sampled background,
and changes the target to a solid color. The resulting registration check compares
physical strips through both the compact and expanded material. This also rejects a
missing transparent lens. It saves error statistics in `projection/projection.json`.
A separate width sample follows contraction through rest and checks for a
one-pixel undershoot at fractional DPI. Keep the cursor and other windows clear.
The strips do not verify the refracting rim, live refresh latency or other
monitors.

Combining `-CheckProjection` and `-CheckLifecycle` also tests the installed
Acrylic mask brush when Desktop Acrylic is available. The original native
region trace shrank monotonically, but the desktop showed 569 → 612 → 528
pixels during one contraction. The check in `acrylic.json` measures the brush
mapping at the current size and with 43 by 33 extra pixels of host extent.
To check the compositor itself, record repeated contractions over a stationary
pattern, then compare both sides of a horizontal strip below the capsule.
Check the center as well as width. Inspect the outermost rows and columns of
the 150% and 200% corners against a reference taken over the same background.

For a visual pass, inspect the rim, text and click areas during partial reversals,
then drag a temporary file over the retracting surface and cancel. Check timer
flyouts for at least a second with the submenu open. A live popup can still be
behind its owner. Compare the actual window order and pointer target. For timing,
stop recording and sample active intervals separately from intentional stillness.

For settings, enter from Music and select Widgets about 210 ms later.
Check the content region below the header on every captured frame, in light
and dark themes. Older content may be replaced immediately. The entire
reading area must not fade to the background between selections. Check the
selected item after rapid changes, narrow and widen around the navigation
breakpoint, and verify that the focused search result receives input. Switch
among Space, Clipboard and Pinned without waiting for the previous read.
Confirm the final page, selection, and real zero when a query has no matches.
The batch check must reacquire both the header and the trailing row by item
because the ListView can recycle either container during that scroll.
Test short, mixed, and larger groups with the header at the top and after
scrolling. After expanding with a pointer, move away and use Space to fold.
Verify the actual first three cards, focus, and selected items in both states.
Begin a fast scroll immediately after expansion. Check the leading edge for
missing rows. Resetting the whole list on a disclosure can discard the prepared
containers even when the configured scroll buffer has its original value.

For the music window, toggle the portrait cover rapidly and watch the corner
when it stops. Check both themes, resize through the split view, then minimize
and restore. The portrait diagnostic checks the title against actual artwork
bounds during interruptions. Check focus while the lyric list is moving.
For a background mesh change compare the final BGRA8 output over the same
blurred texture, with and without the full underlay. Include the last portrait
preset, whose lower boundary crosses the viewport.

## Optional Island readbacks

The backing window can be much larger than the visible Island. The Windows UI diagnostic reads the window-relative region in screen coordinates, verifies the nine owner samples before and after capture, and clips its destination DC to the native region before copying desktop pixels. Rounded corners outside the region stay black. A missing region blocks this supplemental capture. Popup captures use their own automation peer bounds and owner checks. Control readbacks are separate evidence. Review any desktop image locally before sharing it, including translucent backgrounds.
