// Where a card's parts sit, per card design. Lengths are fractions of FIFA 21's 644 × 900 frame: x and widths in % of
// the card's width, y and heights in % of its height, text and image sizes in cqw (1% of the card's width).
//
// DEFAULT is the panel's original layout, measured against the downloaded frames. A design gets its own layout only once
// it has been measured from an in-game capture; FIFA's own futitemraritytunables.json gives each rarity a "shell" (0, 1
// or 2) and its text colours, but no positions, and bigHead is false for every rarity.

export interface Box { left: number; top: number; width: number; height: number }
/** A divider line: horizontal from x1 to x2 at y, or vertical (x1 = x2) from y to y2. Shown with the part it belongs to. */
export interface Rule { x1: number; x2: number; y: number; y2?: number; with: 'column' | 'name' | 'stats' }

export interface CardLayout {
  /** The head's box. 'fill' stretches the image to the box as FIFA does; 'contain' keeps its shape, at the box's bottom. */
  face: Box;
  faceFit: 'fill' | 'contain';
  /** Smaller sizes that show only the frame and face may centre it instead. */
  thumbnailFace?: Box;
  xsFace?: Box;
  /** The left column (rating, position, flag, badge): its centre and width. */
  column: { center: number; width: number };
  rating: { top: number; size: number };
  position: { top: number; size: number };
  nation: { top: number; width: number };
  club: { top: number; width: number };
  /** The name's top, largest size, and the size budget a long name shares out (size = min(size, fit / letters)). */
  name: { top: number; size: number; fit: number };
  stats: { left: number; right: number; top: number; size: number; labelSize: number; labelOpacity: number; weight: number; rowGap: number; pairGap: number };
  details: { top: number };
  /** The rating's and name's font weight. */
  weight: number;
  rules: Rule[];
  /** The rules' colour; FIFA's per-rarity accent colour where known. */
  ruleColor?: string;
}

const CARD_ASPECT = 644 / 900;
/** A square face box from its left edge, its bottom (as CSS bottom, % of height) and its width. */
const squareFace = (left: number, bottom: number, width: number): Box =>
  ({ left, width, height: width * CARD_ASPECT, top: 100 - bottom - width * CARD_ASPECT });

export const DEFAULT_LAYOUT: CardLayout = {
  face: squareFace(35, 48.3, 52),
  faceFit: 'contain',
  thumbnailFace: squareFace(24, 48.3, 52),
  xsFace: squareFace(30, 48.3, 60),
  column: { center: 27, width: 20 },
  rating: { top: 12.5, size: 15 },
  position: { top: 24, size: 6.6 },
  nation: { top: 30.5, width: 12 },
  club: { top: 37.5, width: 11 },
  name: { top: 53, size: 8, fit: 110 },
  stats: { left: 18, right: 18, top: 63, size: 7, labelSize: 6, labelOpacity: 0.85, weight: 700, rowGap: 1.2, pairGap: 1.8 },
  details: { top: 83 },
  weight: 700,
  rules: [],
};

// Flashback (rareflag 51), measured on 2026-10-28 from the maintainer's in-game large view of a custom 84 RM card
// (club screen), aligned to 51_sbc_flashback.png by its borders and chevrons (scale 0.846). The head box is a best fit
// of the uploaded 180 × 180 head: FIFA stretches it to 59% × 50% of the card, the 485:567 shape of the downloaded
// special-card art, so a square texture is drawn about 18% taller than wide. Rules and their colour (#45c9ea, colour 3
// of rarity 51 in futitemraritytunables.json) are as drawn; FIFA's boot icon at the bottom has no panel image.
const FLASHBACK: CardLayout = {
  face: { left: 21.7, top: 14, width: 59, height: 50 },
  faceFit: 'fill',
  column: { center: 27.3, width: 20 },
  rating: { top: 13.5, size: 17 },
  position: { top: 24.9, size: 6.6 },
  nation: { top: 32.5, width: 11.8 },
  club: { top: 41, width: 13.2 },
  name: { top: 52.55, size: 10, fit: 134 },
  stats: { left: 14.2, right: 16, top: 62.6, size: 7.8, labelSize: 7.8, labelOpacity: 1, weight: 600, rowGap: 0, pairGap: 3.9 },
  details: { top: 84.6 },
  weight: 600,
  rules: [
    { x1: 23, x2: 31.1, y: 31.4, with: 'column' },
    { x1: 23, x2: 31.1, y: 40.1, with: 'column' },
    { x1: 21.9, x2: 77.2, y: 61.1, with: 'name' },
    { x1: 50.1, x2: 50.1, y: 64, y2: 81, with: 'stats' },
    { x1: 43.8, x2: 55.7, y: 83.1, with: 'stats' },
  ],
  ruleColor: '#45c9ea',
};

/** Measured layouts by rareflag; every other design uses DEFAULT_LAYOUT. */
export const CARD_LAYOUTS: Readonly<Record<number, CardLayout>> = { 51: FLASHBACK };

export const layoutFor = (rareflag: number): CardLayout => CARD_LAYOUTS[rareflag] ?? DEFAULT_LAYOUT;

/** The face box for a card size. */
export const faceBox = (layout: CardLayout, size: string): Box =>
  (size === 'thumbnail' ? layout.thumbnailFace : size === 'xs' ? layout.xsFace : undefined) ?? layout.face;
