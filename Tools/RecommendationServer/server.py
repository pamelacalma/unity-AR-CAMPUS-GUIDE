#!/usr/bin/env python3
"""
Optional Hybrid POI Recommendation Server for AR Campus Guide.

Pure Python 3 standard library HTTP + SQLite server that complements Unity's
on-device CampusRecommendationEngine with cross-user collaborative popularity
and centralized visit logging.

Endpoints:
  GET  /health               -> 200 {"status": "ok"}
  POST /api/visits           -> persists a room visit to SQLite
  POST /api/recommendations  -> scores candidate POIs and returns top items
"""

import argparse
import contextlib
import json
import math
import os
import sqlite3
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


DEFAULT_DB_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "recommendation_db.sqlite")


class RecommendationStore:
    def __init__(self, db_path: str):
        self.db_path = db_path
        db_dir = os.path.dirname(os.path.abspath(db_path))
        if db_dir and not os.path.exists(db_dir):
            os.makedirs(db_dir, exist_ok=True)
        self._lock = threading.Lock()
        self._init_db()

    def _connect(self) -> sqlite3.Connection:
        conn = sqlite3.connect(self.db_path, check_same_thread=False)
        conn.row_factory = sqlite3.Row
        return conn

    def _init_db(self) -> None:
        with self._lock, contextlib.closing(self._connect()) as conn:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS visits (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    user_id TEXT NOT NULL,
                    room_code TEXT NOT NULL,
                    building TEXT NOT NULL,
                    category TEXT NOT NULL,
                    timestamp_unix INTEGER NOT NULL
                )
                """
            )
            conn.execute(
                "CREATE INDEX IF NOT EXISTS idx_visits_room ON visits(room_code)"
            )
            conn.execute(
                "CREATE INDEX IF NOT EXISTS idx_visits_user ON visits(user_id)"
            )
            conn.commit()

    def record_visit(self, user_id: str, room_code: str, building: str, category: str, ts_unix: int) -> None:
        if not room_code:
            return
        with self._lock, contextlib.closing(self._connect()) as conn:
            conn.execute(
                "INSERT INTO visits (user_id, room_code, building, category, timestamp_unix) VALUES (?, ?, ?, ?, ?)",
                (user_id or "anonymous", room_code.strip(), building or "M", category or "Other", int(ts_unix or time.time())),
            )
            conn.commit()

    def get_popularity_counts(self) -> dict:
        with self._lock, contextlib.closing(self._connect()) as conn:
            rows = conn.execute(
                "SELECT room_code, COUNT(*) AS cnt FROM visits GROUP BY UPPER(room_code)"
            ).fetchall()
        counts = {}
        max_cnt = 1
        for row in rows:
            cnt = int(row["cnt"])
            counts[row["room_code"].upper()] = cnt
            if cnt > max_cnt:
                max_cnt = cnt
        return counts, max_cnt

    def get_user_visits(self, user_id: str) -> dict:
        if not user_id:
            return {}
        with self._lock, contextlib.closing(self._connect()) as conn:
            rows = conn.execute(
                """
                SELECT room_code, COUNT(*) AS cnt, MAX(timestamp_unix) AS last_ts, MAX(category) AS category
                FROM visits
                WHERE user_id = ?
                GROUP BY UPPER(room_code)
                """,
                (user_id,),
            ).fetchall()
        return {
            row["room_code"].upper(): {
                "visitCount": int(row["cnt"]),
                "lastVisitedUnix": int(row["last_ts"]),
                "category": row["category"],
            }
            for row in rows
        }


def _category_short(cat: str) -> str:
    mapping = {
        "Classroom": "Room",
        "Laboratory": "Lab",
        "Restroom": "CR",
        "Office": "Office",
        "Elevator": "Elevator",
        "Ramp": "Ramp",
        "Stairs": "Stairs",
        "Entrance": "Entrance",
    }
    return mapping.get(cat, "POI")


def score_recommendations(store: RecommendationStore, payload: dict) -> list:
    user_id = str(payload.get("userId") or "anonymous")
    pwd_mode = bool(payload.get("pwdMode", False))
    active_building = str(payload.get("activeBuilding") or "ALL").upper()
    max_results = max(1, min(20, int(payload.get("maxResults") or 4)))
    preferred = {str(c).strip().lower() for c in (payload.get("preferredCategories") or []) if c}

    # Merge client-reported visits with SQLite user visits
    user_visits = store.get_user_visits(user_id)
    category_counts = {}
    for v in (payload.get("visits") or []):
        code = str(v.get("roomCode") or "").strip().upper()
        if not code:
            continue
        cnt = int(v.get("visitCount") or 1)
        last_ts = int(v.get("lastVisitedUnix") or time.time())
        cat = str(v.get("category") or "")
        existing = user_visits.get(code)
        if existing is None or cnt > existing["visitCount"]:
            user_visits[code] = {"visitCount": cnt, "lastVisitedUnix": last_ts, "category": cat}
        if cat:
            category_counts[cat.lower()] = category_counts.get(cat.lower(), 0) + cnt

    for info in user_visits.values():
        cat = str(info.get("category") or "").lower()
        if cat and cat not in category_counts:
            category_counts[cat] = info["visitCount"]

    global_counts, max_global = store.get_popularity_counts()
    now_unix = int(time.time())
    prox_max = 40.0

    scored = []
    for cand in (payload.get("candidates") or []):
        code = str(cand.get("code") or "").strip()
        if not code:
            continue
        display_name = str(cand.get("displayName") or code)
        building = str(cand.get("building") or "M").upper()
        category = str(cand.get("category") or "Other")
        is_pwd = bool(cand.get("isPwdAccessible", True))
        has_pos = bool(cand.get("hasWorldPosition", False))
        dist = float(cand.get("distanceMeters", -1.0))
        floor_delta = float(cand.get("floorDelta", 0.0))

        # 1. Proximity
        is_nearby = False
        if has_pos and dist >= 0.0:
            base_prox = max(0.0, min(1.0, 1.0 - dist / prox_max))
            floor_adj = 0.15 if floor_delta < 2.0 else -0.15
            prox_score = max(0.0, min(1.15, base_prox + floor_adj))
            is_nearby = dist <= prox_max * 0.5 and floor_delta < 2.0
        else:
            prox_score = 0.15 + (0.10 if active_building != "ALL" and building == active_building else 0.0)

        # 2. Interest
        cat_lower = category.lower()
        explicit_interest = cat_lower in preferred
        if explicit_interest:
            interest_score = 1.0
        else:
            interest_score = min(1.0, category_counts.get(cat_lower, 0) / 5.0) * 0.5

        # 3. User history + recency
        visit_info = user_visits.get(code.upper())
        visit_count = visit_info["visitCount"] if visit_info else 0
        history_score = 0.0
        if visit_count > 0:
            freq_norm = min(1.0, math.log(1.0 + visit_count) / math.log(10.0))
            days_since = max(0.0, (now_unix - visit_info["lastVisitedUnix"]) / 86400.0)
            recency = math.exp(-days_since / 7.0)
            history_score = 0.65 * freq_norm + 0.35 * recency

        # 4. Collaborative popularity from SQLite
        pop_count = global_counts.get(code.upper(), 0)
        pop_score = min(1.0, math.log(1.0 + pop_count) / math.log(1.0 + max(1, max_global))) if pop_count > 0 else 0.0

        # 5. PWD accessibility
        if pwd_mode:
            if is_pwd:
                access_score = 1.25 if category in ("Elevator", "Ramp") else 1.0
            else:
                access_score = -0.8
        else:
            access_score = 0.2

        total_score = (
            0.36 * prox_score
            + 0.25 * interest_score
            + 0.19 * history_score
            + 0.10 * pop_score
            + 0.10 * access_score
        )
        if active_building != "ALL" and building == active_building:
            total_score += 0.05

        cat_short = _category_short(category)
        if pwd_mode and is_pwd and (category in ("Elevator", "Ramp") or is_nearby):
            reason = f"Accessible · {round(dist)}m" if dist >= 0 else f"Accessible · {cat_short}"
        elif dist >= 0 and is_nearby:
            reason = f"{round(dist)}m away · {cat_short}"
        elif visit_count >= 2:
            reason = f"Frequent · {visit_count} visits"
        elif explicit_interest:
            reason = f"Matches {cat_short}"
        elif pop_count >= 3:
            reason = f"Popular · {pop_count} visits"
        elif dist >= 0:
            reason = f"{round(dist)}m · {cat_short}"
        else:
            reason = f"{building} · {cat_short}"

        scored.append(
            {
                "code": code,
                "displayName": display_name,
                "reason": reason,
                "score": round(total_score, 4),
                "distanceMeters": round(dist, 2) if dist >= 0 else -1.0,
            }
        )

    scored.sort(key=lambda x: (-x["score"], x["code"].lower()))
    return scored[:max_results]


class RecommendationHandler(BaseHTTPRequestHandler):
    store: RecommendationStore = None

    def _send_json(self, status_code: int, body: dict) -> None:
        encoded = json.dumps(body).encode("utf-8")
        self.send_response(status_code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(encoded)))
        self.end_headers()
        self.wfile.write(encoded)

    def _read_json(self) -> dict:
        length = int(self.headers.get("Content-Length") or 0)
        if length <= 0:
            return {}
        raw = self.rfile.read(length)
        return json.loads(raw.decode("utf-8"))

    def do_GET(self) -> None:
        if self.path.rstrip("/") == "/health" or self.path == "/health":
            self._send_json(200, {"status": "ok"})
            return
        self._send_json(404, {"error": "not_found"})

    def do_POST(self) -> None:
        path = self.path.split("?", 1)[0].rstrip("/")
        try:
            payload = self._read_json()
        except Exception as exc:
            self._send_json(400, {"error": f"invalid_json: {exc}"})
            return

        if path == "/api/visits":
            self.store.record_visit(
                str(payload.get("userId") or "anonymous"),
                str(payload.get("roomCode") or ""),
                str(payload.get("building") or "M"),
                str(payload.get("category") or "Other"),
                int(payload.get("timestampUnix") or time.time()),
            )
            self._send_json(200, {"status": "recorded"})
            return

        if path == "/api/recommendations":
            items = score_recommendations(self.store, payload)
            self._send_json(200, {"items": items})
            return

        self._send_json(404, {"error": "not_found"})

    def log_message(self, format: str, *args) -> None:
        # Keep stdout concise
        return


def main() -> None:
    parser = argparse.ArgumentParser(description="AR Campus Guide Hybrid Recommendation Server")
    parser.add_argument("--host", default="0.0.0.0", help="Bind address (default: 0.0.0.0)")
    parser.add_argument("--port", type=int, default=8080, help="Listen port (default: 8080)")
    parser.add_argument("--db", default=DEFAULT_DB_PATH, help="SQLite database path")
    args = parser.parse_args()

    store = RecommendationStore(args.db)
    RecommendationHandler.store = store
    server = ThreadingHTTPServer((args.host, args.port), RecommendationHandler)
    print(f"[RecommendationServer] Listening on http://{args.host}:{args.port} (db: {args.db})", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
