#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [perf-dom] Damage tracking / retained root raster: a page with every kind of change the DOM paints incrementally —
// CSS animations (opacity, colour steps, box-shadow, transform on a big layer), text, a canvas, a caret, scrolling, a
// z-order swap, nodes added / removed, layers (opacity / atlas, blur, drop-shadow, clip-path, blend, backdrop-filter), an
// inline SVG with CSS-animated content and an SVG filter, and a full-screen layered background (a static-run raster) with
// an animation inside it, and full-screen overlays on top (grain that keeps moving, a vignette). Run it twice — normally and with BDV_DOM_FULLPAINT=1 — and the shots must be identical
// (tools/check_dom.cs part 3; `--frames` picks the moment).
//
//   dotnet run -c Release sketches/dom_damage.cs -- --shot a.png --frames 120 --fixed-dt 0.016667 --size 1600x900 --offscreen --dpr 2 --nostats
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;

int frame = 0;
HTMLElement? grain = null, counter = null, blurText = null, mover = null, scroller = null, list = null, winA = null, winB = null, clipInner = null, under = null, blendBase = null;
HTMLCanvasElement? canvas = null;
var fades = new List<HTMLElement>();

Sketch.Run(
    setup: w =>
    {
        DOM.paintCanvasBackground = true;
        var st = document.createElement("style");
        st.textContent = """
            body{margin:0;font:14px Georgia,serif;color:#e6dcc8;background:#101014;
                 background-image:repeating-linear-gradient(0deg,rgba(61,255,122,.03) 0 1px,transparent 1px 3px),radial-gradient(ellipse at 50% 0%,rgba(61,255,122,.08),transparent 70%),linear-gradient(135deg,#1a1820,#0c0b10)}
            .bg2{position:absolute;inset:0;background:radial-gradient(circle at 30% 70%,rgba(200,120,60,.15),transparent 60%),repeating-linear-gradient(90deg,rgba(255,255,255,.02) 0 2px,transparent 2px 5px)}
            .card{position:absolute;padding:10px;background:linear-gradient(#2b2a30,#252429);border:1px solid #9a6440;border-radius:8px;box-shadow:0 6px 20px rgba(0,0,0,.5)}
            .pulse{animation:pulse 1.3s ease-in-out infinite}
            @keyframes pulse{50%{opacity:.35}}
            .alarm{animation:alarm .5s steps(2) infinite}
            @keyframes alarm{50%{background:rgba(255,65,65,.35)}}
            .breathe{animation:breathe 1.1s ease-in-out infinite}
            @keyframes breathe{50%{box-shadow:0 0 14px rgba(61,255,122,.6)}}
            .slide{animation:slide 2s linear infinite}
            @keyframes slide{from{transform:translateX(0)}to{transform:translateX(120px)}}
            .hold{animation:hold 3s ease-in infinite;opacity:0}
            @keyframes hold{0%,60%{opacity:0;transform:translate(0,0)}70%{opacity:1}90%{opacity:0;transform:translate(60px,30px)}100%{opacity:0}}
            .blurbox{filter:blur(3px)}
            .shadowbox{filter:drop-shadow(0 4px 6px rgba(255,180,80,.7))}
            .glass{backdrop-filter:blur(6px);background:rgba(255,255,255,.08)}
            .blend{mix-blend-mode:multiply;background:#c88a58}
            .clip{clip-path:circle(60px at 70px 70px)}
            .fade{opacity:.6}
            .scroll{overflow:auto}
            .row{padding:3px 8px;border-bottom:1px solid #2e2c33}
            .row:nth-child(2n){background:rgba(255,255,255,.04)}
            input{font:14px Georgia;background:#1c1b20;color:#eee;border:1px solid #555;padding:4px}
            .eye{animation:eye 1.7s ease-in-out infinite}
            @keyframes eye{0%,100%{opacity:.8}50%{opacity:1}93%{opacity:.1}}
            """;
        document.head.appendChild(st);
        var body = document.body;
        body.innerHTML = """
            <div class="bg2"></div>
            <div class="card" style="left:20px;top:20px;width:260px"><b>Counter</b> <span id="counter">0</span>
              <div class="pulse" style="margin-top:8px;height:40px;background:linear-gradient(90deg,#6a5446,#c88a58);border-radius:6px;box-shadow:0 2px 6px #000"></div>
              <div class="alarm" style="margin-top:8px;height:24px;border:1px solid #f44">alarm</div>
              <div class="breathe" style="margin-top:8px;height:24px;border:1px solid #3dff7a;color:#3dff7a">status</div>
            </div>
            <div class="card slide" style="left:320px;top:20px;width:300px;height:260px"><h3>Sliding layer</h3>
              <div style="height:150px;background:repeating-linear-gradient(45deg,#333 0 6px,#444 6px 12px)"></div></div>
            <div class="card blurbox" style="left:20px;top:240px;width:260px"><span id="blurtext">blurred 0</span></div>
            <div class="card shadowbox" style="left:20px;top:320px;width:260px;height:80px"><div id="mover" style="position:relative;width:30px;height:30px;background:#e8b830;border-radius:50%"></div></div>
            <div id="under" style="position:absolute;left:700px;top:40px;width:60px;height:60px;background:#3e7a4a"></div>
            <div class="card glass" style="left:660px;top:20px;width:200px;height:140px">glass</div>
            <div id="blendbase" style="position:absolute;left:900px;top:20px;width:200px;height:120px;background:linear-gradient(#89f,#f98)"></div>
            <div class="blend" style="position:absolute;left:950px;top:60px;width:120px;height:60px"></div>
            <div class="clip card" style="left:660px;top:200px;width:160px;height:160px"><div id="clipinner" style="height:100%;background:#468"></div></div>
            <div id="scroller" class="card scroll" style="left:880px;top:200px;width:220px;height:180px"></div>
            <div id="list" class="card" style="left:1130px;top:20px;width:200px"></div>
            <div id="wina" class="card" style="left:320px;top:320px;width:260px;height:160px;z-index:2;background:#2a3040">window A <input id="field" value="caret here"></div>
            <div id="winb" class="card" style="left:420px;top:380px;width:260px;height:160px;z-index:1;background:#402a30">window B</div>
            <canvas id="cv" width="200" height="120" style="position:absolute;left:1130px;top:420px"></canvas>
            <svg style="position:absolute;left:20px;top:560px" width="540" height="200" viewBox="0 0 540 200">
              <defs><linearGradient id="sky" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#0b1633"/><stop offset="1" stop-color="#22345e"/></linearGradient>
                <filter id="soft"><feGaussianBlur stdDeviation="2"/></filter></defs>
              <rect x="10" y="6" width="520" height="188" rx="22" fill="url(#sky)"/>
              <circle cx="40" cy="30" r="1.4" fill="#fff"/><circle cx="160" cy="50" r="0.8" fill="#fff"/><circle cx="300" cy="24" r="1.4" fill="#fff"/><circle cx="420" cy="70" r="0.8" fill="#fff"/>
              <line class="hold" x1="120" y1="20" x2="160" y2="44" stroke="#fff" stroke-width="2" stroke-linecap="round"/>
              <line class="hold" style="animation-delay:1.1s" x1="300" y1="30" x2="340" y2="54" stroke="#fff" stroke-width="2" stroke-linecap="round"/>
              <text x="270" y="150" text-anchor="middle" font-size="80" font-weight="700" fill="#fcd34d">Hearth</text>
              <g class="eye"><ellipse cx="460" cy="150" rx="12" ry="18" fill="#ff3a1a" opacity=".55" filter="url(#soft)"/><ellipse cx="460" cy="150" rx="2" ry="8" fill="#120202"/></g>
            </svg>
            <div class="card" style="left:600px;top:600px;width:600px">
              <div class="fade" id="f0" style="height:20px;background:linear-gradient(135deg,#6a5446,#c88a58)"></div>
              <div id="f1" style="margin-top:4px;height:20px;background:linear-gradient(135deg,#46546a,#58a8c8)"></div>
              <div class="fade" id="f2" style="margin-top:4px;height:20px;background:linear-gradient(135deg,#546a46,#8ac858)"></div>
              <div id="f3" style="margin-top:4px;height:20px;background:linear-gradient(135deg,#6a4654,#c8588a)"></div>
            </div>
            <div id="grain" style="position:fixed;inset:0;z-index:10;pointer-events:none;opacity:.06;background:repeating-linear-gradient(45deg,#fff 0 1px,transparent 1px 4px),repeating-linear-gradient(-45deg,#000 0 1px,transparent 1px 5px)"></div>
            <div style="position:fixed;inset:0;z-index:10;pointer-events:none;box-shadow:inset 0 0 120px rgba(0,0,0,.6)"></div>
            """;
        counter = (HTMLElement)document.getElementById("counter")!;
        grain = (HTMLElement)document.getElementById("grain")!;
        blurText = (HTMLElement)document.getElementById("blurtext")!;
        mover = (HTMLElement)document.getElementById("mover")!;
        scroller = (HTMLElement)document.getElementById("scroller")!;
        list = (HTMLElement)document.getElementById("list")!;
        winA = (HTMLElement)document.getElementById("wina")!;
        winB = (HTMLElement)document.getElementById("winb")!;
        clipInner = (HTMLElement)document.getElementById("clipinner")!;
        under = (HTMLElement)document.getElementById("under")!;
        blendBase = (HTMLElement)document.getElementById("blendbase")!;
        canvas = (HTMLCanvasElement)document.getElementById("cv")!;
        for (int i = 0; i < 4; i++) fades.Add((HTMLElement)document.getElementById("f" + i)!);
        for (int i = 0; i < 40; i++) { var r = document.createElement("div"); r.className = "row"; r.textContent = "Scrolled row " + i; scroller.appendChild(r); }
        for (int i = 0; i < 6; i++) { var r = document.createElement("div"); r.className = "row"; r.textContent = "Item " + i; list.appendChild(r); }
        ((HTMLElement)document.getElementById("field")!).focus();
    },
    update: (w, dt) =>
    {
        frame++;
        if (frame % 3 == 0) counter!.textContent = (frame / 3).ToString();
        // full-screen overlays at the end (film grain jumping every 4 frames, a vignette): drawn over the base raster
        if (frame % 4 == 0 && frame < 170) grain!.style.backgroundPosition = (frame * 7 % 23) + "px " + (frame * 3 % 17) + "px";
        if (frame % 10 == 0) blurText!.textContent = "blurred " + frame / 10;
        mover!.style.left = (frame * 3 % 200) + "px";
        if (frame % 5 == 0) scroller!.scrollTop = frame % 200;
        if (frame % 13 == 0) { var r = document.createElement("div"); r.className = "row"; r.textContent = "Added " + frame; list!.appendChild(r); }
        if (frame % 17 == 0 && list!.children.Count > 3) list.removeChild(list.firstElementChild!);
        if (frame % 30 == 0) { var a = winA!.style.zIndex; winA.style.zIndex = winB!.style.zIndex; winB.style.zIndex = a; }
        if (frame % 8 == 0) clipInner!.style.background = frame % 16 == 0 ? "#468" : "#864";
        under!.style.left = 700 + (frame * 2 % 120) + "px";
        if (frame % 6 == 0) blendBase!.style.background = frame % 12 == 0 ? "linear-gradient(#89f,#f98)" : "linear-gradient(#9f8,#f89)";
        if (frame % 11 == 0) fades[frame / 11 % 4].classList.toggle("fade");
        if (frame % 4 == 0)
        {
            var ctx = canvas!.getContext("2d")!;
            ctx.fillStyle = "#202028"; ctx.fillRect(0, 0, 200, 120);
            ctx.fillStyle = "#e8b830"; ctx.fillRect(frame % 180, 40, 20, 40);
        }
    },
    hud: w => document.render(),
    title: "dom damage", width: 1600, height: 900);
