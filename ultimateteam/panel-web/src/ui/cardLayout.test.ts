import { describe, expect, it } from 'vitest';
import { CARD_LAYOUTS, DEFAULT_LAYOUT, faceBox, layoutFor } from './cardLayout';

const close = (value: number, expected: number) => expect(value).toBeCloseTo(expected, 2);

describe('card layouts', () => {
  it('keeps the original square face box for designs without a measured layout', () => {
    for (const rareflag of [0, 1, 3, 12, 37, 999]) expect(layoutFor(rareflag)).toBe(DEFAULT_LAYOUT);
    const { face } = DEFAULT_LAYOUT;
    // left 35%, bottom 48.3%, width 52% of a 644 × 900 card, square.
    close(face.left, 35); close(face.width, 52);
    close(face.height * 900, face.width * 644);
    close(100 - face.top - face.height, 48.3);
    expect(DEFAULT_LAYOUT.faceFit).toBe('contain');
    expect(DEFAULT_LAYOUT.rules).toEqual([]);
  });

  it('draws the Flashback head stretched to its measured box, inside the card', () => {
    const flashback = layoutFor(51);
    expect(flashback).toBe(CARD_LAYOUTS[51]);
    expect(flashback.face).toEqual({ left: 21.7, top: 14, width: 59, height: 50 });
    expect(flashback.faceFit).toBe('fill');
    // The box is about 18% taller than wide on the card (the 485:567 special-card art shape), not square.
    const tall = (flashback.face.height * 900) / (flashback.face.width * 644);
    expect(tall).toBeGreaterThan(1.15);
    expect(tall).toBeLessThan(1.22);
    expect(flashback.ruleColor).toBe('#45c9ea');
  });

  it('keeps every measured part within the card', () => {
    for (const layout of [DEFAULT_LAYOUT, ...Object.values(CARD_LAYOUTS)]) {
      for (const size of ['xs', 'thumbnail', 'sm', 'lg']) {
        const box = faceBox(layout, size);
        expect(box.left).toBeGreaterThanOrEqual(0);
        expect(box.top).toBeGreaterThanOrEqual(0);
        expect(box.left + box.width).toBeLessThanOrEqual(100);
        expect(box.top + box.height).toBeLessThanOrEqual(100);
      }
      for (const rule of layout.rules) {
        expect(rule.x1).toBeLessThanOrEqual(rule.x2);
        expect(Math.max(rule.x2, rule.y, rule.y2 ?? 0)).toBeLessThanOrEqual(100);
      }
      expect(layout.stats.left + layout.stats.right).toBeLessThan(100);
    }
  });

  it('centres the face in thumbnails only where the layout says so', () => {
    expect(faceBox(DEFAULT_LAYOUT, 'thumbnail').left).toBe(24);
    expect(faceBox(DEFAULT_LAYOUT, 'lg')).toBe(DEFAULT_LAYOUT.face);
    expect(faceBox(layoutFor(51), 'thumbnail')).toBe(layoutFor(51).face);
  });
});
