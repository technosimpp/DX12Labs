using System;
using System.Numerics;

namespace DX12Lab;

public class DX12App : AppBase
{
    private RenderingSystem _renderer;
    private Camera _camera = new();
    private DebugMenu _menu;
    private double _titleTimer;
    private int _frameCount;
    private bool _cWasDown, _fWasDown, _lWasDown, _kWasDown, _zWasDown;
    private bool _tWasDown, _rWasDown, _mWasDown, _oWasDown, _bWasDown;
    private bool _nWasDown, _jWasDown, _yWasDown;

    public DX12App() : base("DX12 Lab", 1280, 720) { }

    protected override void Init()
    {
        _renderer = new RenderingSystem(Window.Hwnd, Window.Width, Window.Height);

        _renderer.DisplacementScale = 0.02f;
        _renderer.TessMax = 16f;

        // Атмосфера считается в линейном HDR, поэтому для неё нужен tone mapping (ACES + гамма).
        _renderer.ToneMappingEnabled = true;

        _menu = new DebugMenu(Window, _renderer);

        Window.OnResize += (width, height) => _renderer.Resize(width, height);
    }

    protected override void OnUpdate(double deltaTime)
    {
        _camera.Update(Input, (float)deltaTime);
        _renderer.CameraPos = _camera.Position;
        _renderer.CameraTarget = _camera.Target;

        bool cDown = Input.IsKeyDown(0x43);
        if (cDown && !_cWasDown)
        {
            _renderer.FrustumCullingEnabled = !_renderer.FrustumCullingEnabled;
            _menu.UpdateCheckbox("Frustum Culling", _renderer.FrustumCullingEnabled);
        }
        _cWasDown = cDown;

        bool fDown = Input.IsKeyDown(0x46);
        if (fDown && !_fWasDown)
        {
            _renderer.FreezeFrustum = !_renderer.FreezeFrustum;
            _menu.UpdateCheckbox("Freeze Frustum", _renderer.FreezeFrustum);
        }
        _fWasDown = fDown;

        bool lDown = Input.IsKeyDown(0x4C);
        if (lDown && !_lWasDown)
        {
            _renderer.ColorCodeLods = !_renderer.ColorCodeLods;
            _menu.UpdateCheckbox("Color-code LODs", _renderer.ColorCodeLods);
        }
        _lWasDown = lDown;

        bool kDown = Input.IsKeyDown(0x4B);
        if (kDown && !_kWasDown)
        {
            _renderer.SkirtsEnabled = !_renderer.SkirtsEnabled;
            _menu.UpdateCheckbox("Skirts (Seams)", _renderer.SkirtsEnabled);
        }
        _kWasDown = kDown;

        bool zDown = Input.IsKeyDown(0x5A);
        if (zDown && !_zWasDown)
        {
            _renderer.WireframeEnabled = !_renderer.WireframeEnabled;
            _menu.UpdateCheckbox("Wireframe", _renderer.WireframeEnabled);
        }
        _zWasDown = zDown;

        // T - включить/выключить TAA
        bool tDown = Input.IsKeyDown(0x54);
        if (tDown && !_tWasDown)
        {
            _renderer.TaaEnabled = !_renderer.TaaEnabled;
            _menu.UpdateCheckbox("TAA", _renderer.TaaEnabled);
        }
        _tWasDown = tDown;

        // R - сбросить историю TAA
        bool rDown = Input.IsKeyDown(0x52);
        if (rDown && !_rWasDown)
        {
            _renderer.ResetTaaHistory();
        }
        _rWasDown = rDown;

        // M - показать/скрыть motion vectors
        bool mDown = Input.IsKeyDown(0x4D);
        if (mDown && !_mWasDown)
        {
            _renderer.ShowMotionVectors = !_renderer.ShowMotionVectors;
            _menu.UpdateCheckbox("Motion Vectors View", _renderer.ShowMotionVectors);
        }
        _mWasDown = mDown;

        // O - включить/остановить анимацию демо-объекта
        bool oDown = Input.IsKeyDown(0x4F);
        if (oDown && !_oWasDown)
        {
            _renderer.TaaDemoAnimated = !_renderer.TaaDemoAnimated;
            _menu.UpdateCheckbox("Animate Demo Object", _renderer.TaaDemoAnimated);
        }
        _oWasDown = oDown;

        // B - поставить демо-объект перед камерой
        bool bDown = Input.IsKeyDown(0x42);
        if (bDown && !_bWasDown)
        {
            Vector3 forward = Vector3.Normalize(_camera.Target - _camera.Position);
            _renderer.PlaceDemoObject(_camera.Position + forward * 60f);
        }
        _bWasDown = bDown;

        // N - атмосфера (небо) вкл/выкл
        bool nDown = Input.IsKeyDown(0x4E);
        if (nDown && !_nWasDown)
        {
            _renderer.AtmosphereSkyEnabled = !_renderer.AtmosphereSkyEnabled;
            _menu.UpdateCheckbox("Atmosphere (Sky)", _renderer.AtmosphereSkyEnabled);
        }
        _nWasDown = nDown;

        // J - влияние атмосферы на объекты вкл/выкл
        bool jDown = Input.IsKeyDown(0x4A);
        if (jDown && !_jWasDown)
        {
            _renderer.AtmosphereObjectsEnabled = !_renderer.AtmosphereObjectsEnabled;
            _menu.UpdateCheckbox("Atmosphere on Objects", _renderer.AtmosphereObjectsEnabled);
        }
        _jWasDown = jDown;

        // Y - переключатель "чистая" / "грязная" атмосфера
        bool yDown = Input.IsKeyDown(0x59);
        if (yDown && !_yWasDown)
        {
            _renderer.AtmosphereDirty = !_renderer.AtmosphereDirty;
            _menu.UpdateCheckbox("Dirty Atmosphere", _renderer.AtmosphereDirty);
        }
        _yWasDown = yDown;

        // Стрелки - направление на солнце (слайдеры в меню при этом не двигаются)
        float dt = (float)deltaTime;
        if (Input.IsKeyDown(0x25)) _renderer.SunYaw -= 40f * dt;    // Left
        if (Input.IsKeyDown(0x27)) _renderer.SunYaw += 40f * dt;    // Right
        if (Input.IsKeyDown(0x26)) _renderer.SunPitch += 30f * dt;  // Up
        if (Input.IsKeyDown(0x28)) _renderer.SunPitch -= 30f * dt;  // Down
        _renderer.SunYaw = ((_renderer.SunYaw % 360f) + 360f) % 360f;
        _renderer.SunPitch = Math.Clamp(_renderer.SunPitch, -15f, 90f);

        _frameCount++;
        _titleTimer += deltaTime;
        if (_titleTimer > 0.1)
        {
            double fps = _frameCount / _titleTimer;
            _menu.SetFps(fps);
            _menu.SetStats(
                _renderer.TerrainRenderedNodes,
                _renderer.TerrainTotalNodes,
                _renderer.TerrainCulledNodes,
                _renderer.TerrainRenderedTriangles,
                _renderer.TerrainLodCounts);

            string taaStatus = _renderer.TaaEnabled ? "ON" : "OFF";
            string skyStatus = _renderer.AtmosphereSkyEnabled ? "ON" : "OFF";
            string objStatus = _renderer.AtmosphereObjectsEnabled ? "ON" : "OFF";
            string airStatus = _renderer.AtmosphereDirty ? "dirty" : "clean";

            Window.SetTitle(
                $"DX12 Lab 3: Atmosphere | Sky: {skyStatus} | Objects: {objStatus} | Air: {airStatus} | Sun: yaw {_renderer.SunYaw:0} elev {_renderer.SunPitch:0} | TAA: {taaStatus} | FPS: {fps:0}");

            _titleTimer = 0;
            _frameCount = 0;
        }
    }

    protected override void OnRender()
    {
        _renderer.Render(Timer.DeltaTime);
    }

    protected override void Shutdown()
    {
        _renderer.Dispose();
    }
}