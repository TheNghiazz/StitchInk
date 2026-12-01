use crate::shapes::{EngineShape, EngineText};
use crate::types::{PaperConfig, PenConfig, PenKind};
use serde::{Deserialize, Serialize};

pub const PAGE_GAP_PX: f32 = 22.0;

#[derive(Clone, Copy, Debug, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct InkPoint {
    pub x: f32,
    pub y: f32,
    pub pressure: f32,
    pub tilt_x: f32,
    pub tilt_y: f32,
    pub timestamp_ms: i64,
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct InkStroke {
    pub id: String,
    pub pen_kind: u32,
    pub color_argb: u32,
    pub base_width_px: f32,
    pub opacity: f32,
    pub pressure_enabled: bool,
    pub points: Vec<InkPoint>,
}

impl InkStroke {
    pub fn kind(&self) -> PenKind {
        PenKind::from_u32(self.pen_kind)
    }

    pub fn from_config(id: String, cfg: PenConfig) -> Self {
        Self {
            id,
            pen_kind: cfg.kind as u32,
            color_argb: cfg.color_argb,
            base_width_px: cfg.base_width_px,
            opacity: cfg.opacity,
            pressure_enabled: cfg.pressure_enabled,
            points: Vec::with_capacity(64),
        }
    }

    pub fn bounds(&self) -> Option<(f32, f32, f32, f32)> {
        let first = self.points.first()?;
        let mut min_x = first.x;
        let mut max_x = first.x;
        let mut min_y = first.y;
        let mut max_y = first.y;
        for p in &self.points[1..] {
            min_x = min_x.min(p.x);
            max_x = max_x.max(p.x);
            min_y = min_y.min(p.y);
            max_y = max_y.max(p.y);
        }
        let pad = self.base_width_px * 1.5;
        Some((min_x - pad, min_y - pad, max_x + pad, max_y + pad))
    }

    pub fn max_y(&self) -> f32 {
        self.points
            .iter()
            .map(|p| p.y)
            .fold(0.0_f32, f32::max)
    }
}

/// Complete serializable content for one page exchanged with C# InkFlow.Storage.
#[derive(Clone, Debug, Default, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct PagePayloadDto {
    #[serde(default)]
    pub strokes: Vec<InkStroke>,
    #[serde(default)]
    pub shapes: Vec<EngineShape>,
    #[serde(default)]
    pub texts: Vec<EngineText>,
}

#[derive(Clone, Debug)]
pub struct PageBackground {
    pub width_px: u32,
    pub height_px: u32,
    pub bgra_premultiplied: Vec<u8>,
    pub version: u64,
}

#[derive(Clone, Debug)]
pub struct EngineImage {
    pub id: String,
    pub x: f32,
    pub y: f32,
    pub width: f32,
    pub height: f32,
    pub px_width: u32,
    pub px_height: u32,
    pub bgra_premultiplied: Vec<u8>,
}

impl EngineImage {
    pub fn bounds(&self) -> (f32, f32, f32, f32) {
        (self.x, self.y, self.x + self.width, self.y + self.height)
    }
}

#[derive(Clone, Debug, Default)]
pub struct SelectionState {
    pub page_idx: usize,
    pub stroke_ids: Vec<String>,
    pub shape_ids: Vec<String>,
    pub text_ids: Vec<String>,
    pub image_ids: Vec<String>,
    pub bounds: Option<(f32, f32, f32, f32)>,
}

impl SelectionState {
    pub fn is_empty(&self) -> bool {
        self.stroke_ids.is_empty()
            && self.shape_ids.is_empty()
            && self.text_ids.is_empty()
            && self.image_ids.is_empty()
    }

    pub fn count(&self) -> usize {
        self.stroke_ids.len()
            + self.shape_ids.len()
            + self.text_ids.len()
            + self.image_ids.len()
    }
}

#[derive(Clone, Debug)]
pub struct EnginePage {
    pub paper: PaperConfig,
    pub strokes: Vec<InkStroke>,
    pub shapes: Vec<EngineShape>,
    pub texts: Vec<EngineText>,
    pub images: Vec<EngineImage>,
    pub background: Option<PageBackground>,
    /// Computed vertical stack offset in world space.
    pub world_x: f32,
    pub world_y: f32,
}

impl EnginePage {
    pub fn new(paper: PaperConfig) -> Self {
        Self {
            paper,
            strokes: Vec::new(),
            shapes: Vec::new(),
            texts: Vec::new(),
            images: Vec::new(),
            background: None,
            world_x: 0.0,
            world_y: 0.0,
        }
    }

    pub fn payload(&self) -> PagePayloadDto {
        PagePayloadDto {
            strokes: self.strokes.clone(),
            shapes: self.shapes.clone(),
            texts: self.texts.clone(),
        }
    }
}

#[derive(Clone, Debug)]
enum HistoryOp {
    AddStroke {
        page_idx: usize,
        stroke: InkStroke,
    },
    AddShape {
        page_idx: usize,
        shape: EngineShape,
    },
    AddText {
        page_idx: usize,
        text: EngineText,
    },
    ReplacePageContent {
        page_idx: usize,
        before: PagePayloadDto,
        after: PagePayloadDto,
    },
}

/// Multi-page vertical document store with document-wide undo/redo and per-page erasing.
#[derive(Debug)]
pub struct DocumentScene {
    pub pages: Vec<EnginePage>,
    pub max_page_width: f32,
    pub total_height: f32,
    pub laser_strokes: Vec<(usize, InkStroke)>,
    pub selection: SelectionState,
    undo_stack: Vec<HistoryOp>,
    redo_stack: Vec<HistoryOp>,
    next_id_counter: u64,
    bg_version_counter: u64,
    erase_tx: Option<(usize, PagePayloadDto)>,
}

impl Default for DocumentScene {
    fn default() -> Self {
        let mut s = Self {
            pages: vec![EnginePage::new(PaperConfig::default())],
            max_page_width: 794.0,
            total_height: 1123.0,
            laser_strokes: Vec::new(),
            selection: SelectionState::default(),
            undo_stack: Vec::new(),
            redo_stack: Vec::new(),
            next_id_counter: 0,
            bg_version_counter: 0,
            erase_tx: None,
        };
        s.recompute_layout();
        s
    }
}

impl DocumentScene {
    const MAX_HISTORY: usize = 150;

    pub fn next_entity_id(&mut self) -> String {
        self.next_id_counter += 1;
        format!("v2-{:016x}", self.next_id_counter)
    }

    pub fn recompute_layout(&mut self) {
        self.max_page_width = self
            .pages
            .iter()
            .map(|p| p.paper.page_width_px)
            .fold(794.0_f32, f32::max);

        let page_count = self.pages.len();
        let mut y = 0.0_f32;
        for (i, page) in self.pages.iter_mut().enumerate() {
            page.world_x = (self.max_page_width - page.paper.page_width_px) * 0.5;
            page.world_y = y;
            y += page.paper.page_height_px;
            if i + 1 < page_count {
                y += PAGE_GAP_PX;
            }
        }
        self.total_height = y.max(200.0);
    }

    pub fn set_pages(&mut self, papers: Vec<PaperConfig>) {
        self.pages = if papers.is_empty() {
            vec![EnginePage::new(PaperConfig::default())]
        } else {
            papers.into_iter().map(EnginePage::new).collect()
        };
        self.undo_stack.clear();
        self.redo_stack.clear();
        self.erase_tx = None;
        self.recompute_layout();
    }

    pub fn append_page(&mut self, paper: PaperConfig) -> usize {
        self.pages.push(EnginePage::new(paper));
        self.recompute_layout();
        self.pages.len() - 1
    }

    pub fn set_page_background(
        &mut self,
        page_idx: usize,
        width_px: u32,
        height_px: u32,
        bgra: Vec<u8>,
    ) -> bool {
        let Some(page) = self.pages.get_mut(page_idx) else {
            return false;
        };
        if width_px == 0
            || height_px == 0
            || bgra.len() != (width_px as usize) * (height_px as usize) * 4
        {
            return false;
        }
        self.bg_version_counter += 1;
        page.background = Some(PageBackground {
            width_px,
            height_px,
            bgra_premultiplied: bgra,
            version: self.bg_version_counter,
        });
        true
    }

    pub fn clear_page_background(&mut self, page_idx: usize) {
        if let Some(page) = self.pages.get_mut(page_idx) {
            page.background = None;
        }
    }

    /// Resolves world coordinates `(wx, wy)` to `(page_idx, local_x, local_y)`.
    pub fn world_to_page(&self, wx: f32, wy: f32) -> (usize, f32, f32) {
        if self.pages.is_empty() {
            return (0, wx, wy);
        }
        for (idx, p) in self.pages.iter().enumerate() {
            let bottom = p.world_y + p.paper.page_height_px + PAGE_GAP_PX * 0.5;
            if wy <= bottom || idx + 1 == self.pages.len() {
                return (idx, wx - p.world_x, wy - p.world_y);
            }
        }
        let last = self.pages.len() - 1;
        let p = &self.pages[last];
        (last, wx - p.world_x, wy - p.world_y)
    }

    pub fn page_at_viewport_center(&self, center_world_y: f32) -> usize {
        self.world_to_page(0.0, center_world_y).0
    }

    pub fn total_stroke_count(&self) -> usize {
        self.pages.iter().map(|p| p.strokes.len()).sum()
    }

    pub fn can_undo(&self) -> bool {
        !self.undo_stack.is_empty()
    }

    pub fn can_redo(&self) -> bool {
        !self.redo_stack.is_empty()
    }

    pub fn commit_stroke(&mut self, page_idx: usize, stroke: InkStroke) {
        if stroke.points.is_empty() || page_idx >= self.pages.len() {
            return;
        }
        self.pages[page_idx].strokes.push(stroke.clone());
        self.push_undo(HistoryOp::AddStroke { page_idx, stroke });
    }

    pub fn commit_shape(&mut self, page_idx: usize, shape: EngineShape) {
        if page_idx >= self.pages.len() {
            return;
        }
        self.pages[page_idx].shapes.push(shape.clone());
        self.push_undo(HistoryOp::AddShape { page_idx, shape });
    }

    pub fn commit_text(&mut self, page_idx: usize, text: EngineText) {
        if text.text.trim().is_empty() || page_idx >= self.pages.len() {
            return;
        }
        self.pages[page_idx].texts.push(text.clone());
        self.push_undo(HistoryOp::AddText { page_idx, text });
    }

    pub fn add_image(&mut self, page_idx: usize, image: EngineImage) -> bool {
        if page_idx >= self.pages.len()
            || image.px_width == 0
            || image.px_height == 0
            || image.bgra_premultiplied.len() != (image.px_width as usize) * (image.px_height as usize) * 4
        {
            return false;
        }
        self.pages[page_idx].images.push(image);
        true
    }

    pub fn commit_laser_stroke(&mut self, page_idx: usize, stroke: InkStroke) {
        if stroke.points.is_empty() || page_idx >= self.pages.len() {
            return;
        }
        self.laser_strokes.push((page_idx, stroke));
    }

    pub fn clear_laser_strokes(&mut self) -> bool {
        if self.laser_strokes.is_empty() {
            return false;
        }
        self.laser_strokes.clear();
        true
    }

    pub fn clear_selection(&mut self) -> bool {
        if self.selection.is_empty() {
            return false;
        }
        self.selection = SelectionState::default();
        true
    }

    pub fn select_in_rect(&mut self, page_idx: usize, x0: f32, y0: f32, x1: f32, y1: f32) -> bool {
        let Some(page) = self.pages.get(page_idx) else {
            return false;
        };
        let min_x = x0.min(x1);
        let max_x = x0.max(x1);
        let min_y = y0.min(y1);
        let max_y = y0.max(y1);

        let mut sel = SelectionState {
            page_idx,
            ..Default::default()
        };

        for st in &page.strokes {
            if let Some((l, t, r, b)) = st.bounds() {
                if r >= min_x && l <= max_x && b >= min_y && t <= max_y
                    && st.points.iter().any(|p| p.x >= min_x && p.x <= max_x && p.y >= min_y && p.y <= max_y)
                {
                    sel.stroke_ids.push(st.id.clone());
                }
            }
        }
        for sh in &page.shapes {
            let (l, t, r, b) = sh.bounds();
            if r >= min_x && l <= max_x && b >= min_y && t <= max_y {
                sel.shape_ids.push(sh.id.clone());
            }
        }
        for tx in &page.texts {
            let (l, t, r, b) = tx.bounds();
            if r >= min_x && l <= max_x && b >= min_y && t <= max_y {
                sel.text_ids.push(tx.id.clone());
            }
        }
        for im in &page.images {
            let (l, t, r, b) = im.bounds();
            if r >= min_x && l <= max_x && b >= min_y && t <= max_y {
                sel.image_ids.push(im.id.clone());
            }
        }

        self.selection = sel;
        self.recompute_selection_bounds();
        !self.selection.is_empty()
    }

    pub fn select_in_lasso(&mut self, page_idx: usize, poly: &[(f32, f32)]) -> bool {
        if poly.len() < 3 || page_idx >= self.pages.len() {
            self.selection = SelectionState::default();
            return false;
        }
        let page = &self.pages[page_idx];
        let mut sel = SelectionState {
            page_idx,
            ..Default::default()
        };

        for st in &page.strokes {
            if st.points.iter().any(|p| point_in_polygon(p.x, p.y, poly)) {
                sel.stroke_ids.push(st.id.clone());
            }
        }
        for sh in &page.shapes {
            let (l, t, r, b) = sh.bounds();
            let cx = (l + r) * 0.5;
            let cy = (t + b) * 0.5;
            if point_in_polygon(cx, cy, poly)
                || point_in_polygon(l, t, poly)
                || point_in_polygon(r, b, poly)
            {
                sel.shape_ids.push(sh.id.clone());
            }
        }
        for tx in &page.texts {
            let (l, t, r, b) = tx.bounds();
            if point_in_polygon((l + r) * 0.5, (t + b) * 0.5, poly) {
                sel.text_ids.push(tx.id.clone());
            }
        }
        for im in &page.images {
            let (l, t, r, b) = im.bounds();
            if point_in_polygon((l + r) * 0.5, (t + b) * 0.5, poly) {
                sel.image_ids.push(im.id.clone());
            }
        }

        self.selection = sel;
        self.recompute_selection_bounds();
        !self.selection.is_empty()
    }

    pub fn recompute_selection_bounds(&mut self) {
        let idx = self.selection.page_idx;
        let Some(page) = self.pages.get(idx) else {
            self.selection.bounds = None;
            return;
        };
        let mut min_x = f32::MAX;
        let mut min_y = f32::MAX;
        let mut max_x = f32::MIN;
        let mut max_y = f32::MIN;
        let mut any = false;

        let mut expand = |l: f32, t: f32, r: f32, b: f32| {
            min_x = min_x.min(l);
            min_y = min_y.min(t);
            max_x = max_x.max(r);
            max_y = max_y.max(b);
            any = true;
        };

        for st in &page.strokes {
            if self.selection.stroke_ids.contains(&st.id) {
                if let Some((l, t, r, b)) = st.bounds() {
                    expand(l, t, r, b);
                }
            }
        }
        for sh in &page.shapes {
            if self.selection.shape_ids.contains(&sh.id) {
                let (l, t, r, b) = sh.bounds();
                expand(l, t, r, b);
            }
        }
        for tx in &page.texts {
            if self.selection.text_ids.contains(&tx.id) {
                let (l, t, r, b) = tx.bounds();
                expand(l, t, r, b);
            }
        }
        for im in &page.images {
            if self.selection.image_ids.contains(&im.id) {
                let (l, t, r, b) = im.bounds();
                expand(l, t, r, b);
            }
        }

        self.selection.bounds = if any {
            Some((min_x - 4.0, min_y - 4.0, max_x + 4.0, max_y + 4.0))
        } else {
            None
        };
    }

    pub fn translate_selection(&mut self, dx: f32, dy: f32) -> bool {
        if self.selection.is_empty() {
            return false;
        }
        let idx = self.selection.page_idx;
        let Some(page) = self.pages.get_mut(idx) else {
            return false;
        };
        for st in &mut page.strokes {
            if self.selection.stroke_ids.contains(&st.id) {
                for p in &mut st.points {
                    p.x += dx;
                    p.y += dy;
                }
            }
        }
        for sh in &mut page.shapes {
            if self.selection.shape_ids.contains(&sh.id) {
                sh.x0 += dx;
                sh.y0 += dy;
                sh.x1 += dx;
                sh.y1 += dy;
            }
        }
        for tx in &mut page.texts {
            if self.selection.text_ids.contains(&tx.id) {
                tx.x += dx;
                tx.y += dy;
            }
        }
        for im in &mut page.images {
            if self.selection.image_ids.contains(&im.id) {
                im.x += dx;
                im.y += dy;
            }
        }
        self.recompute_selection_bounds();
        true
    }

    pub fn delete_selection(&mut self) -> Option<usize> {
        if self.selection.is_empty() {
            return None;
        }
        let idx = self.selection.page_idx;
        let page = self.pages.get_mut(idx)?;
        let before = page.payload();
        let stroke_ids = &self.selection.stroke_ids;
        let shape_ids = &self.selection.shape_ids;
        let text_ids = &self.selection.text_ids;
        let image_ids = &self.selection.image_ids;

        page.strokes.retain(|s| !stroke_ids.contains(&s.id));
        page.shapes.retain(|s| !shape_ids.contains(&s.id));
        page.texts.retain(|t| !text_ids.contains(&t.id));
        page.images.retain(|im| !image_ids.contains(&im.id));

        let after = page.payload();
        self.selection = SelectionState::default();
        if before != after {
            self.push_undo(HistoryOp::ReplacePageContent {
                page_idx: idx,
                before,
                after,
            });
        }
        Some(idx)
    }

    pub fn record_page_replace_undo(&mut self, page_idx: usize, before: PagePayloadDto) -> bool {
        let Some(page) = self.pages.get(page_idx) else {
            return false;
        };
        let after = page.payload();
        if before == after {
            return false;
        }
        self.push_undo(HistoryOp::ReplacePageContent {
            page_idx,
            before,
            after,
        });
        true
    }

    pub fn export_selection_payload(&self) -> Option<PagePayloadDto> {
        if self.selection.is_empty() {
            return None;
        }
        let page = self.pages.get(self.selection.page_idx)?;
        let strokes = page
            .strokes
            .iter()
            .filter(|s| self.selection.stroke_ids.contains(&s.id))
            .cloned()
            .collect();
        let shapes = page
            .shapes
            .iter()
            .filter(|s| self.selection.shape_ids.contains(&s.id))
            .cloned()
            .collect();
        let texts = page
            .texts
            .iter()
            .filter(|t| self.selection.text_ids.contains(&t.id))
            .cloned()
            .collect();
        Some(PagePayloadDto {
            strokes,
            shapes,
            texts,
        })
    }

    pub fn paste_payload(
        &mut self,
        page_idx: usize,
        payload: PagePayloadDto,
        offset_x: f32,
        offset_y: f32,
    ) -> bool {
        if page_idx >= self.pages.len()
            || (payload.strokes.is_empty() && payload.shapes.is_empty() && payload.texts.is_empty())
        {
            return false;
        }

        let before = self.pages[page_idx].payload();
        let mut new_sel = SelectionState {
            page_idx,
            ..Default::default()
        };

        let mut new_strokes = Vec::with_capacity(payload.strokes.len());
        for mut st in payload.strokes {
            st.id = self.next_entity_id();
            for p in &mut st.points {
                p.x += offset_x;
                p.y += offset_y;
            }
            new_sel.stroke_ids.push(st.id.clone());
            new_strokes.push(st);
        }

        let mut new_shapes = Vec::with_capacity(payload.shapes.len());
        for mut sh in payload.shapes {
            sh.id = self.next_entity_id();
            sh.x0 += offset_x;
            sh.y0 += offset_y;
            sh.x1 += offset_x;
            sh.y1 += offset_y;
            new_sel.shape_ids.push(sh.id.clone());
            new_shapes.push(sh);
        }

        let mut new_texts = Vec::with_capacity(payload.texts.len());
        for mut tx in payload.texts {
            tx.id = self.next_entity_id();
            tx.x += offset_x;
            tx.y += offset_y;
            new_sel.text_ids.push(tx.id.clone());
            new_texts.push(tx);
        }

        let page = &mut self.pages[page_idx];
        page.strokes.extend(new_strokes);
        page.shapes.extend(new_shapes);
        page.texts.extend(new_texts);

        let after = page.payload();
        self.push_undo(HistoryOp::ReplacePageContent {
            page_idx,
            before,
            after,
        });
        self.selection = new_sel;
        self.recompute_selection_bounds();
        !self.selection.is_empty()
    }

    pub fn clone_selection(&mut self, offset_x: f32, offset_y: f32) -> Option<usize> {
        let page_idx = self.selection.page_idx;
        let payload = self.export_selection_payload()?;
        let selected_images: Vec<EngineImage> = self
            .pages
            .get(page_idx)?
            .images
            .iter()
            .filter(|im| self.selection.image_ids.contains(&im.id))
            .cloned()
            .collect();

        if payload.strokes.is_empty()
            && payload.shapes.is_empty()
            && payload.texts.is_empty()
            && selected_images.is_empty()
        {
            return None;
        }

        let had_vector =
            !payload.strokes.is_empty() || !payload.shapes.is_empty() || !payload.texts.is_empty();
        if had_vector {
            self.paste_payload(page_idx, payload, offset_x, offset_y);
        } else {
            self.selection = SelectionState {
                page_idx,
                ..Default::default()
            };
        }

        if !selected_images.is_empty() {
            let mut cloned_img_ids = Vec::with_capacity(selected_images.len());
            let mut cloned_imgs = Vec::with_capacity(selected_images.len());
            for mut im in selected_images {
                im.id = self.next_entity_id();
                im.x += offset_x;
                im.y += offset_y;
                cloned_img_ids.push(im.id.clone());
                cloned_imgs.push(im);
            }
            if let Some(page) = self.pages.get_mut(page_idx) {
                page.images.extend(cloned_imgs);
            }
            self.selection.image_ids.extend(cloned_img_ids);
            self.recompute_selection_bounds();
        }

        Some(page_idx)
    }

    pub fn align_selection(&mut self, align_mode: u32) -> Option<usize> {
        if self.selection.is_empty() {
            return None;
        }
        let idx = self.selection.page_idx;
        let page = self.pages.get_mut(idx)?;

        let mut min_x = f32::MAX;
        let mut min_y = f32::MAX;
        let mut max_x = f32::MIN;
        let mut max_y = f32::MIN;
        let mut item_count = 0usize;

        for st in &page.strokes {
            if self.selection.stroke_ids.contains(&st.id) {
                if let Some((l, t, r, b)) = st.bounds() {
                    min_x = min_x.min(l);
                    min_y = min_y.min(t);
                    max_x = max_x.max(r);
                    max_y = max_y.max(b);
                    item_count += 1;
                }
            }
        }
        for sh in &page.shapes {
            if self.selection.shape_ids.contains(&sh.id) {
                let (l, t, r, b) = sh.bounds();
                min_x = min_x.min(l);
                min_y = min_y.min(t);
                max_x = max_x.max(r);
                max_y = max_y.max(b);
                item_count += 1;
            }
        }
        for tx in &page.texts {
            if self.selection.text_ids.contains(&tx.id) {
                let (l, t, r, b) = tx.bounds();
                min_x = min_x.min(l);
                min_y = min_y.min(t);
                max_x = max_x.max(r);
                max_y = max_y.max(b);
                item_count += 1;
            }
        }
        for im in &page.images {
            if self.selection.image_ids.contains(&im.id) {
                let (l, t, r, b) = im.bounds();
                min_x = min_x.min(l);
                min_y = min_y.min(t);
                max_x = max_x.max(r);
                max_y = max_y.max(b);
                item_count += 1;
            }
        }

        if item_count < 2 {
            return None;
        }

        let target_cx = (min_x + max_x) * 0.5;
        let target_cy = (min_y + max_y) * 0.5;
        let compute_delta = |l: f32, t: f32, r: f32, b: f32| -> (f32, f32) {
            match align_mode {
                0 => (min_x - l, 0.0),                         // Left
                1 => (target_cx - (l + r) * 0.5, 0.0),         // Center X
                2 => (max_x - r, 0.0),                         // Right
                3 => (0.0, min_y - t),                         // Top
                4 => (0.0, target_cy - (t + b) * 0.5),         // Middle Y
                5 => (0.0, max_y - b),                         // Bottom
                _ => (0.0, 0.0),
            }
        };

        let before = page.payload();
        for st in &mut page.strokes {
            if self.selection.stroke_ids.contains(&st.id) {
                if let Some((l, t, r, b)) = st.bounds() {
                    let (dx, dy) = compute_delta(l, t, r, b);
                    for p in &mut st.points {
                        p.x += dx;
                        p.y += dy;
                    }
                }
            }
        }
        for sh in &mut page.shapes {
            if self.selection.shape_ids.contains(&sh.id) {
                let (l, t, r, b) = sh.bounds();
                let (dx, dy) = compute_delta(l, t, r, b);
                sh.x0 += dx;
                sh.y0 += dy;
                sh.x1 += dx;
                sh.y1 += dy;
            }
        }
        for tx in &mut page.texts {
            if self.selection.text_ids.contains(&tx.id) {
                let (l, t, r, b) = tx.bounds();
                let (dx, dy) = compute_delta(l, t, r, b);
                tx.x += dx;
                tx.y += dy;
            }
        }
        for im in &mut page.images {
            if self.selection.image_ids.contains(&im.id) {
                let (l, t, r, b) = im.bounds();
                let (dx, dy) = compute_delta(l, t, r, b);
                im.x += dx;
                im.y += dy;
            }
        }

        let after = page.payload();
        if before != after {
            self.push_undo(HistoryOp::ReplacePageContent {
                page_idx: idx,
                before,
                after,
            });
        }
        self.recompute_selection_bounds();
        Some(idx)
    }

    pub fn replace_selection_payload(
        &mut self,
        replacement: PagePayloadDto,
        select_inserted: bool,
    ) -> Option<usize> {
        if self.selection.is_empty() {
            return None;
        }
        let idx = self.selection.page_idx;
        if idx >= self.pages.len() {
            return None;
        }

        let before = self.pages[idx].payload();
        let stroke_ids = &self.selection.stroke_ids;
        let shape_ids = &self.selection.shape_ids;
        let text_ids = &self.selection.text_ids;
        let image_ids = &self.selection.image_ids;

        {
            let page = &mut self.pages[idx];
            page.strokes.retain(|s| !stroke_ids.contains(&s.id));
            page.shapes.retain(|s| !shape_ids.contains(&s.id));
            page.texts.retain(|t| !text_ids.contains(&t.id));
            page.images.retain(|im| !image_ids.contains(&im.id));
        }

        let mut new_sel = SelectionState {
            page_idx: idx,
            ..Default::default()
        };
        let mut new_strokes = Vec::with_capacity(replacement.strokes.len());
        for mut st in replacement.strokes {
            st.id = self.next_entity_id();
            new_sel.stroke_ids.push(st.id.clone());
            new_strokes.push(st);
        }
        let mut new_shapes = Vec::with_capacity(replacement.shapes.len());
        for mut sh in replacement.shapes {
            sh.id = self.next_entity_id();
            new_sel.shape_ids.push(sh.id.clone());
            new_shapes.push(sh);
        }
        let mut new_texts = Vec::with_capacity(replacement.texts.len());
        for mut tx in replacement.texts {
            tx.id = self.next_entity_id();
            new_sel.text_ids.push(tx.id.clone());
            new_texts.push(tx);
        }

        let page = &mut self.pages[idx];
        page.strokes.extend(new_strokes);
        page.shapes.extend(new_shapes);
        page.texts.extend(new_texts);
        let after = page.payload();

        if before != after {
            self.push_undo(HistoryOp::ReplacePageContent {
                page_idx: idx,
                before,
                after,
            });
        }

        if select_inserted && !new_sel.is_empty() {
            self.selection = new_sel;
            self.recompute_selection_bounds();
        } else {
            self.selection = SelectionState::default();
        }
        Some(idx)
    }

    pub fn clear_page(&mut self, page_idx: usize) -> bool {
        let Some(page) = self.pages.get_mut(page_idx) else {
            return false;
        };
        if page.strokes.is_empty() && page.shapes.is_empty() && page.texts.is_empty() {
            return false;
        }
        let before = page.payload();
        page.strokes.clear();
        page.shapes.clear();
        page.texts.clear();
        self.push_undo(HistoryOp::ReplacePageContent {
            page_idx,
            before,
            after: PagePayloadDto::default(),
        });
        true
    }

    pub fn load_page_payload(&mut self, page_idx: usize, payload: PagePayloadDto) -> bool {
        let Some(page) = self.pages.get_mut(page_idx) else {
            return false;
        };
        page.strokes = payload.strokes;
        page.shapes = payload.shapes;
        page.texts = payload.texts;
        true
    }

    pub fn begin_erase_transaction(&mut self, page_idx: usize) {
        if self.erase_tx.is_none() {
            if let Some(page) = self.pages.get(page_idx) {
                self.erase_tx = Some((page_idx, page.payload()));
            }
        }
    }

    pub fn commit_erase_transaction(&mut self) -> Option<usize> {
        let (page_idx, before) = self.erase_tx.take()?;
        let after = self.pages.get(page_idx)?.payload();
        if before == after {
            return None;
        }
        self.push_undo(HistoryOp::ReplacePageContent {
            page_idx,
            before,
            after,
        });
        Some(page_idx)
    }

    /// Erases strokes, shapes, and texts on `page_idx`. Never modifies PDF background.
    pub fn apply_erase_segment(
        &mut self,
        page_idx: usize,
        e0: (f32, f32),
        e1: (f32, f32),
        radius: f32,
        whole_stroke: bool,
    ) -> bool {
        if page_idx >= self.pages.len() {
            return false;
        }
        let r = radius.max(3.0);
        let q_min_x = e0.0.min(e1.0) - r;
        let q_max_x = e0.0.max(e1.0) + r;
        let q_min_y = e0.1.min(e1.1) - r;
        let q_max_y = e0.1.max(e1.1) + r;

        let mut modified = false;
        let old_strokes = std::mem::take(&mut self.pages[page_idx].strokes);
        let mut next_strokes = Vec::with_capacity(old_strokes.len());

        for stroke in old_strokes {
            let Some((b_min_x, b_min_y, b_max_x, b_max_y)) = stroke.bounds() else {
                continue;
            };
            if b_max_x < q_min_x || b_min_x > q_max_x || b_max_y < q_min_y || b_min_y > q_max_y {
                next_strokes.push(stroke);
                continue;
            }

            if whole_stroke {
                if intersects_capsule(&stroke.points, e0, e1, r + stroke.base_width_px * 0.45) {
                    modified = true;
                } else {
                    next_strokes.push(stroke);
                }
            } else {
                match split_stroke_by_capsule(&stroke, e0, e1, r, || self.next_entity_id()) {
                    Some(frags) => {
                        modified = true;
                        next_strokes.extend(frags);
                    }
                    None => next_strokes.push(stroke),
                }
            }
        }
        self.pages[page_idx].strokes = next_strokes;

        // Also erase shapes or text boxes hit by eraser
        let prev_shape_len = self.pages[page_idx].shapes.len();
        self.pages[page_idx].shapes.retain(|sh| {
            let (l, t, ri, bo) = sh.bounds();
            let outside = ri < q_min_x || l > q_max_x || bo < q_min_y || t > q_max_y;
            outside
        });
        if self.pages[page_idx].shapes.len() != prev_shape_len {
            modified = true;
        }

        let prev_text_len = self.pages[page_idx].texts.len();
        self.pages[page_idx].texts.retain(|tx| {
            let (l, t, ri, bo) = tx.bounds();
            let outside = ri < q_min_x || l > q_max_x || bo < q_min_y || t > q_max_y;
            outside
        });
        if self.pages[page_idx].texts.len() != prev_text_len {
            modified = true;
        }

        modified
    }

    pub fn undo(&mut self) -> Option<usize> {
        let op = self.undo_stack.pop()?;
        let affected_page = match &op {
            HistoryOp::AddStroke { page_idx, stroke } => {
                if let Some(page) = self.pages.get_mut(*page_idx) {
                    if let Some(pos) = page.strokes.iter().rposition(|x| x.id == stroke.id) {
                        page.strokes.remove(pos);
                    }
                }
                *page_idx
            }
            HistoryOp::AddShape { page_idx, shape } => {
                if let Some(page) = self.pages.get_mut(*page_idx) {
                    if let Some(pos) = page.shapes.iter().rposition(|x| x.id == shape.id) {
                        page.shapes.remove(pos);
                    }
                }
                *page_idx
            }
            HistoryOp::AddText { page_idx, text } => {
                if let Some(page) = self.pages.get_mut(*page_idx) {
                    if let Some(pos) = page.texts.iter().rposition(|x| x.id == text.id) {
                        page.texts.remove(pos);
                    }
                }
                *page_idx
            }
            HistoryOp::ReplacePageContent { page_idx, before, .. } => {
                if let Some(page) = self.pages.get_mut(*page_idx) {
                    page.strokes = before.strokes.clone();
                    page.shapes = before.shapes.clone();
                    page.texts = before.texts.clone();
                }
                *page_idx
            }
        };
        self.redo_stack.push(op);
        if self.selection.page_idx == affected_page {
            self.selection = SelectionState::default();
        }
        Some(affected_page)
    }

    pub fn redo(&mut self) -> Option<usize> {
        let op = self.redo_stack.pop()?;
        let affected_page = match &op {
            HistoryOp::AddStroke { page_idx, stroke } => {
                if let Some(page) = self.pages.get_mut(*page_idx) {
                    page.strokes.push(stroke.clone());
                }
                *page_idx
            }
            HistoryOp::AddShape { page_idx, shape } => {
                if let Some(page) = self.pages.get_mut(*page_idx) {
                    page.shapes.push(shape.clone());
                }
                *page_idx
            }
            HistoryOp::AddText { page_idx, text } => {
                if let Some(page) = self.pages.get_mut(*page_idx) {
                    page.texts.push(text.clone());
                }
                *page_idx
            }
            HistoryOp::ReplacePageContent { page_idx, after, .. } => {
                if let Some(page) = self.pages.get_mut(*page_idx) {
                    page.strokes = after.strokes.clone();
                    page.shapes = after.shapes.clone();
                    page.texts = after.texts.clone();
                }
                *page_idx
            }
        };
        self.undo_stack.push(op);
        if self.selection.page_idx == affected_page {
            self.selection = SelectionState::default();
        }
        Some(affected_page)
    }

    fn push_undo(&mut self, op: HistoryOp) {
        self.undo_stack.push(op);
        if self.undo_stack.len() > Self::MAX_HISTORY {
            self.undo_stack.remove(0);
        }
        self.redo_stack.clear();
    }
}

fn dist_sq_point_to_segment(p: (f32, f32), a: (f32, f32), b: (f32, f32)) -> f32 {
    let abx = b.0 - a.0;
    let aby = b.1 - a.1;
    let len_sq = abx * abx + aby * aby;
    if len_sq < 1e-6 {
        let dx = p.0 - a.0;
        let dy = p.1 - a.1;
        return dx * dx + dy * dy;
    }
    let t = (((p.0 - a.0) * abx + (p.1 - a.1) * aby) / len_sq).clamp(0.0, 1.0);
    let cx = a.0 + abx * t;
    let cy = a.1 + aby * t;
    let dx = p.0 - cx;
    let dy = p.1 - cy;
    dx * dx + dy * dy
}

fn intersects_capsule(pts: &[InkPoint], e0: (f32, f32), e1: (f32, f32), r: f32) -> bool {
    let r_sq = r * r;
    for p in pts {
        if dist_sq_point_to_segment((p.x, p.y), e0, e1) <= r_sq {
            return true;
        }
    }
    for win in pts.windows(2) {
        let mid = ((win[0].x + win[1].x) * 0.5, (win[0].y + win[1].y) * 0.5);
        if dist_sq_point_to_segment(mid, e0, e1) <= r_sq {
            return true;
        }
    }
    false
}

fn split_stroke_by_capsule<F>(
    stroke: &InkStroke,
    e0: (f32, f32),
    e1: (f32, f32),
    radius: f32,
    mut next_id: F,
) -> Option<Vec<InkStroke>>
where
    F: FnMut() -> String,
{
    let hit_r = radius + stroke.base_width_px * 0.35;
    let hit_r_sq = hit_r * hit_r;

    let max_step = (radius * 0.5).max(3.0);
    let mut dense = Vec::with_capacity(stroke.points.len() * 2);
    if let Some(&first) = stroke.points.first() {
        dense.push(first);
    }
    for win in stroke.points.windows(2) {
        let a = win[0];
        let b = win[1];
        let dist = (b.x - a.x).hypot(b.y - a.y);
        if dist > max_step {
            let steps = (dist / max_step).ceil().clamp(2.0, 32.0) as usize;
            for s in 1..steps {
                let t = s as f32 / steps as f32;
                dense.push(InkPoint {
                    x: a.x + (b.x - a.x) * t,
                    y: a.y + (b.y - a.y) * t,
                    pressure: a.pressure + (b.pressure - a.pressure) * t,
                    tilt_x: a.tilt_x + (b.tilt_x - a.tilt_x) * t,
                    tilt_y: a.tilt_y + (b.tilt_y - a.tilt_y) * t,
                    timestamp_ms: a.timestamp_ms
                        + ((b.timestamp_ms - a.timestamp_ms) as f32 * t) as i64,
                });
            }
        }
        dense.push(b);
    }

    let mut cut_any = false;
    let mut fragments: Vec<Vec<InkPoint>> = Vec::new();
    let mut current: Vec<InkPoint> = Vec::new();

    for pt in dense {
        if dist_sq_point_to_segment((pt.x, pt.y), e0, e1) <= hit_r_sq {
            cut_any = true;
            if current.len() >= 2 {
                fragments.push(std::mem::take(&mut current));
            } else {
                current.clear();
            }
        } else {
            current.push(pt);
        }
    }
    if current.len() >= 2 {
        fragments.push(current);
    }

    if !cut_any {
        return None;
    }

    let out = fragments
        .into_iter()
        .map(|pts| InkStroke {
            id: next_id(),
            pen_kind: stroke.pen_kind,
            color_argb: stroke.color_argb,
            base_width_px: stroke.base_width_px,
            opacity: stroke.opacity,
            pressure_enabled: stroke.pressure_enabled,
            points: pts,
        })
        .collect();
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_line(id: &str, kind: PenKind) -> InkStroke {
        InkStroke {
            id: id.to_string(),
            pen_kind: kind as u32,
            color_argb: 0xFF000000,
            base_width_px: 3.0,
            opacity: 1.0,
            pressure_enabled: true,
            points: vec![
                InkPoint {
                    x: 0.0,
                    y: 0.0,
                    pressure: 0.5,
                    tilt_x: 0.0,
                    tilt_y: 0.0,
                    timestamp_ms: 0,
                },
                InkPoint {
                    x: 100.0,
                    y: 0.0,
                    pressure: 0.5,
                    tilt_x: 0.0,
                    tilt_y: 0.0,
                    timestamp_ms: 100,
                },
            ],
        }
    }

    #[test]
    fn multipage_layout_stacks_vertically_and_maps_world_y() {
        let mut doc = DocumentScene::default();
        doc.append_page(PaperConfig::default());
        assert_eq!(doc.pages.len(), 2);
        assert!((doc.pages[1].world_y - (1123.0 + PAGE_GAP_PX)).abs() < 1e-3);
        let (idx, _, local_y) = doc.world_to_page(100.0, 1200.0);
        assert_eq!(idx, 1);
        assert!((local_y - (1200.0 - 1123.0 - PAGE_GAP_PX)).abs() < 1e-3);
    }

    #[test]
    fn undo_redo_restores_strokes_and_shapes() {
        let mut doc = DocumentScene::default();
        doc.commit_stroke(0, sample_line("s1", PenKind::Fountain));
        assert_eq!(doc.pages[0].strokes.len(), 1);
        assert_eq!(doc.undo(), Some(0));
        assert_eq!(doc.pages[0].strokes.len(), 0);
        assert_eq!(doc.redo(), Some(0));
        assert_eq!(doc.pages[0].strokes.len(), 1);
    }

    #[test]
    fn precision_and_whole_stroke_eraser_work() {
        let mut doc = DocumentScene::default();
        doc.commit_stroke(0, sample_line("s1", PenKind::Ballpoint));
        doc.begin_erase_transaction(0);
        assert!(doc.apply_erase_segment(0, (50.0, -5.0), (50.0, 5.0), 8.0, false));
        assert_eq!(doc.commit_erase_transaction(), Some(0));
        assert_eq!(doc.pages[0].strokes.len(), 2);

        // Whole stroke erase removes one fragment
        doc.begin_erase_transaction(0);
        assert!(doc.apply_erase_segment(0, (10.0, 0.0), (15.0, 0.0), 8.0, true));
        assert_eq!(doc.commit_erase_transaction(), Some(0));
        assert_eq!(doc.pages[0].strokes.len(), 1);
    }

    #[test]
    fn background_validation_rejects_mismatched_buffer() {
        let mut doc = DocumentScene::default();
        assert!(!doc.set_page_background(0, 10, 10, vec![0u8; 100]));
        assert!(doc.set_page_background(0, 10, 10, vec![255u8; 400]));
        assert!(doc.pages[0].background.is_some());
    }

    #[test]
    fn select_rect_lasso_translate_delete_and_laser_work() {
        let mut doc = DocumentScene::default();
        doc.commit_stroke(0, sample_line("s1", PenKind::Fountain));
        assert!(doc.select_in_rect(0, 0.0, -10.0, 60.0, 10.0));
        assert_eq!(doc.selection.stroke_ids, vec!["s1"]);
        assert!(doc.translate_selection(15.0, 25.0));
        assert!((doc.pages[0].strokes[0].points[0].x - 15.0).abs() < 0.01);

        assert!(doc.clear_selection());
        let lasso = vec![(0.0, 15.0), (140.0, 15.0), (140.0, 35.0), (0.0, 35.0)];
        assert!(doc.select_in_lasso(0, &lasso));
        assert_eq!(doc.delete_selection(), Some(0));
        assert!(doc.pages[0].strokes.is_empty());
        assert_eq!(doc.undo(), Some(0));
        assert_eq!(doc.pages[0].strokes.len(), 1);

        doc.commit_laser_stroke(0, sample_line("l1", PenKind::Ballpoint));
        assert_eq!(doc.laser_strokes.len(), 1);
        assert!(doc.clear_laser_strokes());
        assert!(doc.laser_strokes.is_empty());
    }

    #[test]
    fn selection_clone_paste_align_and_replace_work() {
        let mut doc = DocumentScene::default();
        doc.commit_stroke(0, sample_line("s1", PenKind::Fountain));
        doc.commit_shape(
            0,
            crate::shapes::EngineShape {
                id: "sh1".into(),
                kind: 1,
                filled: false,
                x0: 100.0,
                y0: 10.0,
                x1: 160.0,
                y1: 60.0,
                color_argb: 0xFF000000,
                stroke_width_px: 2.0,
                opacity: 1.0,
            },
        );
        assert!(doc.select_in_rect(0, -10.0, -10.0, 170.0, 70.0));
        assert_eq!(doc.selection.count(), 2);

        let exported = doc.export_selection_payload().unwrap();
        assert_eq!(exported.strokes.len(), 1);
        assert_eq!(exported.shapes.len(), 1);

        assert_eq!(doc.clone_selection(20.0, 20.0), Some(0));
        assert_eq!(doc.pages[0].strokes.len(), 2);
        assert_eq!(doc.pages[0].shapes.len(), 2);
        assert_eq!(doc.selection.count(), 2);

        assert_eq!(doc.align_selection(0), Some(0));
        assert!(doc.paste_payload(0, exported, 30.0, 30.0));
        assert_eq!(doc.pages[0].strokes.len(), 3);

        let replacement = PagePayloadDto {
            strokes: vec![],
            shapes: vec![],
            texts: vec![crate::shapes::EngineText {
                id: String::new(),
                x: 40.0,
                y: 40.0,
                font_size_px: 18.0,
                color_argb: 0xFF000000,
                text: "Hello".into(),
            }],
        };
        assert_eq!(doc.replace_selection_payload(replacement, false), Some(0));
        assert!(doc.selection.is_empty());
        assert_eq!(doc.pages[0].texts.len(), 1);
    }
}

fn point_in_polygon(px: f32, py: f32, poly: &[(f32, f32)]) -> bool {
    let mut inside = false;
    let n = poly.len();
    if n < 3 {
        return false;
    }
    let mut j = n - 1;
    for i in 0..n {
        let (xi, yi) = poly[i];
        let (xj, yj) = poly[j];
        let intersect = ((yi > py) != (yj > py))
            && (px < (xj - xi) * (py - yi) / ((yj - yi).abs().max(1e-6) * (yj - yi).signum()) + xi);
        if intersect {
            inside = !inside;
        }
        j = i;
    }
    inside
}
