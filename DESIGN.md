# VictusHallGuard — Design System (`DESIGN.md`)

## Visual World: Warm Alabaster Swiss Precision Console (Braun / Teenage Engineering Discipline)
- **Mode:** Operate (native Windows WPF desktop utility for HP Victus 16-s0xxx / 8BD4).
- **Refusals:** No dark gamer/carbon clichés, no equal-size card grids, no cramped right-hand sidebar competing with live telemetry.

## Palette Tokens (`App.xaml`)
- **Paper Surfaces:** `PaperGround #F4F3EF`, `PaperWhite #FFFFFF`, `PaperSubtle #ECEAE3`
- **Rules:** `RuleLine #D8D5CC`, `RuleSoft #E6E4DC`
- **Left Navigation Spine:** `SpineBg #151618`, `SpineHover #23252A`, `SpineActive #2B2E35`
- **Ink:** `InkBlack #111214`, `InkBody #3F424A`, `InkMuted #71757F`
- **Signals:** `SwissRed #DC2626` (sole primary action & danger), `SwissGreen #059669`, `SwissAmber #D97706`, `SwissCobalt #2563EB`

## Topology
1. **Left 68px Dark Anodized Spine:** Live status LED + `VH` mark, 4 clean icon views (`Canlı`, `Pil`, `Günlük`, `Ayarlar`), bottom quick actions (`Ekran`, `Test`).
2. **Top 52px Studio Header (`WindowChrome`):** Brand, board spec, status pill, sole primary red action (`Çantaya Koy • Hibernate S4`), custom caption controls.
3. **Full-Width Live Stage:** Physical 240° thermal Arc Gauge + 58pt light display temperature paired with a 4-row Swiss ruled spec table above a millimeter-grid 120s chart and session peak strip.
4. **Bottom 46px Status Strip:** AC/Battery state, idle progress bar, and Stay-Awake Bypass toggle.
