const focusZoom = 3.3;
const minimumSpan = 96; // 2.4 m of floor at 25 mm per map unit
const edgeMargin = 0.20;
const framePadding = 6;

const clamp = (value, min, max) => Math.max(min, Math.min(value, max));
const coordinate = value => Number.isFinite(value) && Math.abs(value) <= 200_000_000;
const validPoint = point => coordinate(point?.x) && coordinate(point?.y);
const validRect = rect => validPoint(rect) && rect.width > 0 && rect.width <= 2064 && rect.height > 0 && rect.height <= 2064;
const contains = (rect, point) => point.x >= rect.x && point.x < rect.x + rect.width
  && point.y >= rect.y && point.y < rect.y + rect.height;
const fit = (width, height, image) => Math.min(width / image.width, height / image.height);
const turnPoint = (point, turned) => turned ? { x: -point.y, y: point.x } : point;
const turnRect = (rect, turned) => turned ? { x: -rect.y - rect.height, y: rect.x, width: rect.height, height: rect.width } : rect;

function frameAxis(center, position, span, start, length, room, trail, roomChanged, axis, size) {
  const safeDistance = span * (0.5 - edgeMargin);
  const displacement = Math.abs(position - center);
  const roomClipped = roomChanged && room[size] <= span * 0.88 && displacement > span * 0.16
    && (room[axis] < center - span * 0.55 || room[axis] + room[size] > center + span * 0.55);
  if (displacement <= safeDistance && !roomClipped) return center;

  const roomCenter = room ? room[axis] + room[size] / 2 : position;
  const trailCenter = trail ? trail[axis] + trail[size] / 2 : position;
  const bias = (roomCenter - position) * 0.65 + (trailCenter - position) * 0.35;
  let target = position + clamp(bias, -span * 0.22, span * 0.22);

  // When the room and local trail fit with a margin, keep both in view.
  const contextStart = Math.min(position, room?.[axis] ?? position, trail?.[axis] ?? position);
  const contextEnd = Math.max(position, room ? room[axis] + room[size] : position,
    trail ? trail[axis] + trail[size] : position);
  const contextRadius = span * 0.44;
  if (contextEnd - contextStart <= 2 * contextRadius)
    target = clamp(target, contextEnd - contextRadius, contextStart + contextRadius);

  // Leave some space outside the floor plan so outside walls and the marker stay visible.
  const middle = start + length / 2;
  const min = Math.min(middle, start + span * 0.38);
  const max = Math.max(middle, start + length - span * 0.38);
  return clamp(clamp(target, min, max), position - safeDistance, position + safeDistance);
}

export function vacuumViewport(geometry, run, width, height, previous) {
  const image = geometry?.image;
  const robot = geometry?.robot;
  if (!validRect(image) || !validPoint(robot) || !contains(image, robot) || width < 30 || height < 30) return null;

  const overviewWidth = width >= 560 && height >= 125 ? 148 : 0;
  const focusWidth = width - overviewWidth;
  const usableWidth = focusWidth - 2 * framePadding;
  const usableHeight = height - 2 * framePadding;
  const shortEdge = Math.min(usableWidth, usableHeight);
  const nativeFit = fit(usableWidth, usableHeight, image);
  const quarterTurnFit = fit(usableHeight, usableWidth, image);
  const current = previous?.run === run ? previous : null;
  const turned = current?.turned ?? quarterTurnFit > nativeFit * 1.08;
  const span = current?.span ?? Math.max(minimumSpan, shortEdge / ((turned ? quarterTurnFit : nativeFit) * focusZoom));

  const map = turnRect(image, turned);
  const point = turnPoint(robot, turned);
  const room = validRect(geometry.room) && contains(geometry.room, robot) ? turnRect(geometry.room, turned) : null;
  const trail = validRect(geometry.recentPath) ? turnRect(geometry.recentPath, turned) : null;
  const roomId = room && Number.isInteger(geometry.roomId) ? geometry.roomId : null;
  const roomChanged = roomId !== null && roomId !== current?.roomId;
  const scale = shortEdge / span;
  const viewWidth = focusWidth / scale;
  const viewHeight = height / scale;
  const x = frameAxis(current?.x, point.x, viewWidth, map.x, map.width, room, trail, roomChanged, "x", "width");
  const y = frameAxis(current?.y, point.y, viewHeight, map.y, map.height, room, trail, roomChanged, "y", "height");
  const view = { x: x - viewWidth / 2, y: y - viewHeight / 2, width: viewWidth, height: viewHeight };
  return { run, turned, span, x, y, scale, view, map, point, focusWidth, overviewWidth, roomId: roomId ?? current?.roomId };
}

function drawMap(ctx, picture, image, turned, scale, x, y) {
  ctx.save();
  ctx.translate(x, y);
  ctx.scale(scale, scale);
  if (turned) ctx.rotate(Math.PI / 2);
  ctx.drawImage(picture, image.x, image.y, image.width, image.height);
  ctx.restore();
}

function drawRobot(ctx, x, y, radius) {
  ctx.beginPath();
  ctx.arc(x, y, radius, 0, 2 * Math.PI);
  ctx.fillStyle = "#66f0ff";
  ctx.fill();
  ctx.lineWidth = Math.max(2, radius * 0.32);
  ctx.strokeStyle = "#101923";
  ctx.stroke();
  ctx.beginPath();
  ctx.arc(x, y, radius * 0.29, 0, 2 * Math.PI);
  ctx.fillStyle = "#101923";
  ctx.fill();
}

export function createVacuumViewport(state) {
  const canvas = document.createElement("canvas");
  canvas.className = "vacuum-map-viewport";
  canvas.setAttribute("role", "img");
  canvas.setAttribute("aria-label", "Roborock S5 map around the robot");
  const ctx = canvas.getContext("2d");
  let lastPicture;
  let lastWidth;
  let lastHeight;

  return { canvas, update(picture, { geometry, run }, frame) {
    if (!ctx || !validRect(geometry?.image) || !validPoint(geometry.robot)
        || !contains(geometry.image, geometry.robot)) return false;
    const width = frame.clientWidth;
    const height = frame.clientHeight;
    if (width < 30 || height < 30) return true; // The contextual rotation can hide this panel.
    if (picture === lastPicture && width === lastWidth && height === lastHeight) return true;

    const viewport = vacuumViewport(geometry, run, width, height, state.viewport);
    state.viewport = viewport;
    const { turned, scale, view, map, point, focusWidth, overviewWidth } = viewport;
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    canvas.width = Math.round(width * dpr);
    canvas.height = Math.round(height * dpr);
    ctx.setTransform(canvas.width / width, 0, 0, canvas.height / height, 0, 0);

    ctx.save();
    ctx.beginPath();
    ctx.rect(0, 0, focusWidth, height);
    ctx.clip();
    drawMap(ctx, picture, geometry.image, turned, scale, -view.x * scale, -view.y * scale);
    drawRobot(ctx, (point.x - view.x) * scale, (point.y - view.y) * scale, Math.max(13, 7 * scale + 3));
    ctx.restore();

    if (overviewWidth) {
      ctx.fillStyle = "#293d4b";
      ctx.fillRect(focusWidth, 0, 1, height);
      const miniScale = fit(overviewWidth - 20, height - 20, map);
      const left = focusWidth + (overviewWidth - map.width * miniScale) / 2;
      const top = (height - map.height * miniScale) / 2;
      drawMap(ctx, picture, geometry.image, turned, miniScale, left - map.x * miniScale, top - map.y * miniScale);
      const x0 = Math.max(view.x, map.x);
      const y0 = Math.max(view.y, map.y);
      const x1 = Math.min(view.x + view.width, map.x + map.width);
      const y1 = Math.min(view.y + view.height, map.y + map.height);
      const x = left + (x0 - map.x) * miniScale;
      const y = top + (y0 - map.y) * miniScale;
      const w = (x1 - x0) * miniScale;
      const h = (y1 - y0) * miniScale;
      ctx.strokeStyle = "#101923";
      ctx.lineWidth = 5;
      ctx.strokeRect(x, y, w, h);
      ctx.strokeStyle = "#f4fffe";
      ctx.lineWidth = 2.5;
      ctx.strokeRect(x, y, w, h);
      drawRobot(ctx, left + (point.x - map.x) * miniScale, top + (point.y - map.y) * miniScale, 4.5);
    }

    lastPicture = picture;
    lastWidth = width;
    lastHeight = height;
    return true;
  } };
}
