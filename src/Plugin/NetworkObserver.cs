using System;
using System.Reflection;
using System.Threading;
using HarmonyLib;

namespace NyangTalk.GameLink
{
    /// <summary>Passive prefix; never suppresses the original or changes arguments, filters, or return values.</summary>
    public sealed class NetworkObserver : IDisposable
    {
        private Harmony _patch;
        private static NetworkObserver _active;
        private bool _capturing, _observed;
        private string _text;
        private int _captureThread;
        public bool Installed { get { return _patch != null; } }
        public void Install(MethodInfo method)
        {
            if (Installed) return;
            if (method == null) throw new MissingMethodException("network send contract unavailable");
            var patch = new Harmony("local.nyangtalk.send-observer." + Guid.NewGuid().ToString("N"));
            Action<string> prefix = Observe;
            try { patch.Patch(method, prefix: new HarmonyMethod(prefix.Method)); }
            catch { patch.UnpatchSelf(); throw; }
            _patch = patch; _active = this;
        }
        private static void Observe(string __0)
        {
            var current = _active;
            if (current != null && current._capturing && current._captureThread == Thread.CurrentThread.ManagedThreadId && __0 == current._text) current._observed = true;
        }
        public bool? Invoke(string text, Action invokeNative)
        {
            _text = text; _observed = false; _captureThread = Thread.CurrentThread.ManagedThreadId; _capturing = true;
            try { invokeNative(); return Installed ? (bool?)_observed : null; }
            finally { _capturing = false; _text = null; }
        }
        public void Dispose()
        {
            _capturing = false;
            if (object.ReferenceEquals(_active, this)) _active = null;
            if (_patch != null) { _patch.UnpatchSelf(); _patch = null; }
        }
    }
}
