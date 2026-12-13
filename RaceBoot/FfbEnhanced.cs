using System;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace RaceBoot
{
    // ENHANCED force feedback (Scud Race style), an option on top of Ffb: it changes the spring, the damper and the
    // constant force that Ffb.Tick is about to send. Off, nothing changes.
    //
    // The 9OsGP car never really slides: the game cancels its sideways speed and, in a drift, only turns the body
    // ("car body drift angle" FSM, drift_angle in degrees, + = nose to the right). So the forces come from:
    // - cornering: turn rate x speed (the lateral acceleration) gives a self-aligning pull back to the centre;
    // - drifting: drift_angle gives a counter-steer pull on top, and the cornering weight is held at its peak so
    //   the wheel never goes light in a slide; a kick as the drift starts and a buzz while it lasts;
    // - hits: the game's "crash" FSM (crashing) and very sudden changes of velocity; a rumble while scraping.
    // Forces below are + = pull right.
    public static class FfbEnhanced
    {
        // ---- F1 > Controls > Wheel, under the force feedback settings ----
        public static void Draw(float s, GUIStyle header, GUIStyle label, GUIStyle small, GUIStyle button, GUIStyle on)
        {
            bool enhanced = Settings.FfbEnhanced;
            if (Wheel.ToggleRow(L.T("Retour de force ENHANCED"), ref enhanced, label, button, on, s)) Settings.FfbEnhanced = enhanced;
            if (!enhanced) return;
            GUILayout.Label(L.T("ENHANCED (style Scud Race) : le volant s'alourdit en virage et reste lourd en dérapage. Force générale règle tout ; Rappel au centre règle le premier et le dernier curseur, Glisse et chocs les autres."), small);
            Settings.FfbAlign = Row(L.T("Poids en virage"), L.T("Rappel qui ramène le volant au centre, croissant avec la force du virage."), Settings.FfbAlign, s, label, small);
            Settings.FfbDrift = Row(L.T("Contre-braquage en dérapage"), L.T("En dérapage, une traction vers le contre-braquage qui croît avec l'angle de glisse, en plus du poids en virage."), Settings.FfbDrift, s, label, small);
            Settings.FfbBuzz = Row(L.T("Vibration en dérapage"), L.T("Vibration pendant les dérapages : plus forte avec l'accélérateur, plus aiguë avec la vitesse."), Settings.FfbBuzz, s, label, small);
            Settings.FfbHits = Row(L.T("Chocs"), L.T("Secousse quand la voiture touche un mur ou une autre voiture, dans le sens où elle est poussée."), Settings.FfbHits, s, label, small);
            Settings.FfbScrape = Row(L.T("Frottement"), L.T("Grondement en frottant contre un mur ou une autre voiture."), Settings.FfbScrape, s, label, small);
            Settings.FfbCentre = Row(L.T("Ressort central"), L.T("Part gardée du ressort d'origine qui se raidit avec la vitesse : du poids en ligne droite."), Settings.FfbCentre, s, label, small);
        }

        // 0 to 200 %, by steps of 5 %.
        static float Row(string name, string help, float v, float s, GUIStyle label, GUIStyle small)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(name, label, GUILayout.Height(34 * s), GUILayout.Width(300 * s));
            float n = Mathf.Round(GUILayout.HorizontalSlider(v, 0f, 2f, GUILayout.Height(34 * s)) * 20f) / 20f;
            GUILayout.Label(Mathf.RoundToInt(n * 100f) + " %", label, GUILayout.Width(80 * s));
            GUILayout.EndHorizontal();
            GUILayout.Label(help, small);
            return n;
        }

        // ---- the car's PlayMaker variables, read by reflection ----
        static Rigidbody? car;
        static object? angleVar, crashVar, accelVar;
        static PropertyInfo? angleVal, crashVal, accelVal;

        static object? FsmVar(GameObject go, string fsmName, string kind, string name)
        {
            foreach (var mb in go.GetComponents<MonoBehaviour>())
            {
                if (mb == null || mb.GetType().Name != "PlayMakerFSM") continue;
                if (mb.GetType().GetProperty("FsmName")?.GetValue(mb, null) as string != fsmName) continue;
                var vars = mb.GetType().GetProperty("FsmVariables")?.GetValue(mb, null);
                return vars?.GetType().GetMethod(kind, new[] { typeof(string) })?.Invoke(vars, new object[] { name });
            }
            return null;
        }

        static void Resolve(Rigidbody rb)
        {
            if (rb == car) return;
            car = rb; angleVar = crashVar = accelVar = null; angleVal = crashVal = accelVal = null;
            try
            {
                angleVar = FsmVar(rb.gameObject, "car body drift angle", "GetFsmFloat", "drift_angle");
                crashVar = FsmVar(rb.gameObject, "crash", "GetFsmBool", "crashing");
                accelVar = FsmVar(rb.gameObject, "INPUT", "GetFsmFloat", "accelerate");
                angleVal = angleVar?.GetType().GetProperty("Value");
                crashVal = crashVar?.GetType().GetProperty("Value");
                accelVal = accelVar?.GetType().GetProperty("Value");
            }
            catch (Exception e) { Debug.Log("[RaceBoot] FFB ENHANCED: FSM lookup " + e.Message); }
            Debug.Log("[RaceBoot] FFB ENHANCED: car found, drift angle " + (angleVar != null) + ", crash " + (crashVar != null));
        }

        static T Read<T>(object? v, PropertyInfo? p, T fallback)
        {
            try { if (v != null && p != null) return (T)p.GetValue(v, null); } catch { }
            return fallback;
        }

        // ---- state ----
        static float buzzSide = 1f, buzzFlipAt, buzzLevel, alignF, peak, kickUntil, kickF, joltUntil, joltF, joltStart, nextLog;
        static float driftChangedAt = -10f;
        static bool wasDrifting, wasCrashing;
        static Vector3 lastV;

        // k: the overall strength; springCoef, damperCoef, magnitude: what Ffb is about to send (DirectInput units).
        public static void Apply(Rigidbody? rb, bool paused, float k, ref int springCoef, ref int damperCoef, ref int magnitude)
        {
            if (!Settings.FfbEnhanced || paused || rb == null || Time.timeScale <= 0f) { buzzLevel = 0f; return; }
            Resolve(rb);
            float dt = Mathf.Max(Time.deltaTime, 1e-3f), now = Time.unscaledTime;
            float centering = Settings.FfbCentering, effects = Settings.FfbEffects;

            var v = rb.linearVelocity;
            float ms = new Vector3(v.x, 0f, v.z).magnitude, kmh = ms * 3.6f;
            float lat = rb.angularVelocity.y * ms;              // lateral acceleration, m/s2 (+ = turning right)

            // Cornering weight: pulls back to the centre, grows with the load, saturates (about 1.4 g).
            float target = -(float)Math.Tanh(lat / 14f) * 0.55f * Mathf.Clamp01(kmh / 30f);
            alignF = Mathf.Lerp(alignF, target, 1f - Mathf.Exp(-dt / 0.06f));

            // Drift: a counter-steer pull with the slide angle, the cornering weight held at its peak, an entry kick.
            float angle = Read(angleVar, angleVal, 0f);
            bool drifting = Mathf.Abs(angle) > 3f && kmh > 40f;
            peak = drifting ? Mathf.Max(peak - 0.3f * dt, Mathf.Abs(alignF)) : Mathf.Abs(alignF);
            float weight = drifting ? Mathf.Sign(alignF != 0f ? alignF : -angle) * Mathf.Max(Mathf.Abs(alignF), peak) : alignF;
            float counter = drifting ? -Mathf.Clamp(angle / 25f, -1f, 1f) * 0.5f : 0f;
            if (drifting && !wasDrifting) { kickF = -Mathf.Sign(angle) * 0.35f; kickUntil = now + 0.15f; }
            // The drift code sets the car's velocity and rotation abruptly (entry, exit): not hits.
            if (drifting != wasDrifting) driftChangedAt = now;
            wasDrifting = drifting;
            float kick = now < kickUntil ? kickF : 0f;

            // Drift buzz: stronger with the throttle and the speed, higher pitched with the speed. Played through the
            // constant force, flipping side every half period (a DirectInput sine effect pulsed on a Fanatec wheel).
            float throttle = Mathf.Clamp01(Read(accelVar, accelVal, 0f));
            float speed01 = Mathf.Clamp01(kmh / 400f);
            float buzzTarget = drifting ? Settings.FfbBuzz * effects * (0.3f + 0.7f * throttle) * (0.4f + 0.6f * speed01) * 0.45f : 0f;
            buzzLevel = Mathf.Lerp(buzzLevel, buzzTarget, 1f - Mathf.Exp(-dt / 0.08f));
            float hz = 18f + 22f * speed01;
            if (now >= buzzFlipAt) { buzzSide = -buzzSide; buzzFlipAt = now + 0.5f / hz; }
            float buzzWave = buzzLevel > 0.005f ? buzzSide * buzzLevel : 0f;

            // Hits: the game's crash flag, or (outside a drift) a very sudden change of velocity; the wheel is thrown
            // the way the car is pushed. A rumble while the crash flag stays on (scraping).
            bool crashing = Read(crashVar, crashVal, false);
            var dvLocal = rb.transform.InverseTransformDirection(v - lastV);
            float dv = (v - lastV).magnitude / dt;
            lastV = v;
            bool bigDv = dv > 400f && !drifting && now - driftChangedAt > 0.3f;
            if ((bigDv || (crashing && !wasCrashing)) && now > joltUntil - 0.1f)
            {
                joltF = (dvLocal.x != 0f ? Mathf.Sign(dvLocal.x) : (UnityEngine.Random.value < 0.5f ? -1f : 1f)) * Mathf.Clamp(dv / 600f, 0.4f, 1f);
                joltStart = now; joltUntil = now + 0.22f;
            }
            wasCrashing = crashing;
            float jolt = now < joltUntil ? joltF * (1f - (now - joltStart) / 0.22f) : 0f;
            float rumble = crashing && ms > 5f ? (Mathf.Sin(now * 2f * Mathf.PI * 28f) > 0f ? 0.12f : -0.12f) : 0f;

            float right = weight * Settings.FfbAlign * centering
                + (counter * Settings.FfbDrift + kick * Settings.FfbDrift + jolt * Settings.FfbHits + rumble * Settings.FfbScrape) * effects
                + buzzWave;
            right = Mathf.Clamp(right, -1f, 1f);
            // DirectInput's constant force on X: + = pull left (as Ffb's own slide force).
            float di = Settings.FfbInvert ? right : -right;
            magnitude = (int)(di * 10000f * k);
            springCoef = (int)(springCoef * Settings.FfbCentre);
            damperCoef = Math.Max(damperCoef, (int)(10000f * k * 0.08f));

            if (Settings.FfbDebug && now >= nextLog)
            {
                nextLog = now + 1f;
                Debug.Log(string.Format(CultureInfo.InvariantCulture,
                    "[RaceBoot] FFB ENHANCED kmh={0:F0} lat={1:F1} angle={2:F1} crash={3} align={4:F2} weight={5:F2} counter={6:F2} jolt={7:F2} buzz={8:F2} out={9:F2} spring={10}",
                    kmh, lat, angle, crashing, alignF, weight, counter, jolt, buzzLevel, right, springCoef));
            }
        }
    }
}
