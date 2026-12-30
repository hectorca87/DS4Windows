using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using DS4Windows;

namespace DS4WinWPF.DS4Control;

public class Debouncer(TimeSpan duration)
{
    private readonly List<DebouncerEntry> _debouncers = new();
    private readonly DS4State _modifiedState = new();
    private TimeSpan _duration = duration;

    public void AddDebouncer(string name)
    {
        var (getter, setter) = ResolveFieldAccessors(name);
        for (int i = 0; i < _debouncers.Count; i++)
        {
            if (string.Equals(_debouncers[i].Name, name, StringComparison.Ordinal))
            {
                _debouncers[i] = new DebouncerEntry(name, getter, setter, new DebouncerInstance(_duration));
                return;
            }
        }

        _debouncers.Add(new DebouncerEntry(name, getter, setter, new DebouncerInstance(_duration)));
    }

    public DS4State ProcessInput(DS4State cState)
    {
        if (_duration.TotalMilliseconds == 0 || _debouncers.Count == 0) return cState;

        cState.CopyTo(_modifiedState);
        for (int i = 0; i < _debouncers.Count; i++)
        {
            var entry = _debouncers[i];
            bool current = entry.Getter(_modifiedState);
            bool debounced = entry.Instance.ProcessInput(current, cState.ReportTimeStamp);
            entry.Setter(_modifiedState, debounced);
        }

        return _modifiedState;
    }

    public void SetDuration(TimeSpan newDuration)
    {
        _duration = newDuration;
        for (int i = 0; i < _debouncers.Count; i++)
        {
            _debouncers[i].Instance.Duration = newDuration;
        }
    }

    private static (Func<DS4State, bool> Getter, Action<DS4State, bool> Setter) ResolveFieldAccessors(string name)
    {
        return name switch
        {
            nameof(DS4State.Square) => (s => s.Square, (s, v) => s.Square = v),
            nameof(DS4State.Triangle) => (s => s.Triangle, (s, v) => s.Triangle = v),
            nameof(DS4State.Circle) => (s => s.Circle, (s, v) => s.Circle = v),
            nameof(DS4State.Cross) => (s => s.Cross, (s, v) => s.Cross = v),
            nameof(DS4State.DpadUp) => (s => s.DpadUp, (s, v) => s.DpadUp = v),
            nameof(DS4State.DpadDown) => (s => s.DpadDown, (s, v) => s.DpadDown = v),
            nameof(DS4State.DpadLeft) => (s => s.DpadLeft, (s, v) => s.DpadLeft = v),
            nameof(DS4State.DpadRight) => (s => s.DpadRight, (s, v) => s.DpadRight = v),
            nameof(DS4State.L1) => (s => s.L1, (s, v) => s.L1 = v),
            nameof(DS4State.L2Btn) => (s => s.L2Btn, (s, v) => s.L2Btn = v),
            nameof(DS4State.L3) => (s => s.L3, (s, v) => s.L3 = v),
            nameof(DS4State.R1) => (s => s.R1, (s, v) => s.R1 = v),
            nameof(DS4State.R2Btn) => (s => s.R2Btn, (s, v) => s.R2Btn = v),
            nameof(DS4State.R3) => (s => s.R3, (s, v) => s.R3 = v),
            nameof(DS4State.Share) => (s => s.Share, (s, v) => s.Share = v),
            nameof(DS4State.Options) => (s => s.Options, (s, v) => s.Options = v),
            nameof(DS4State.PS) => (s => s.PS, (s, v) => s.PS = v),
            nameof(DS4State.Mute) => (s => s.Mute, (s, v) => s.Mute = v),
            nameof(DS4State.Touch1) => (s => s.Touch1, (s, v) => s.Touch1 = v),
            nameof(DS4State.Touch2) => (s => s.Touch2, (s, v) => s.Touch2 = v),
            nameof(DS4State.TouchButton) => (s => s.TouchButton, (s, v) => s.TouchButton = v),
            nameof(DS4State.TouchRight) => (s => s.TouchRight, (s, v) => s.TouchRight = v),
            nameof(DS4State.TouchLeft) => (s => s.TouchLeft, (s, v) => s.TouchLeft = v),
            nameof(DS4State.Touch1Finger) => (s => s.Touch1Finger, (s, v) => s.Touch1Finger = v),
            nameof(DS4State.Touch2Fingers) => (s => s.Touch2Fingers, (s, v) => s.Touch2Fingers = v),
            nameof(DS4State.OutputTouchButton) => (s => s.OutputTouchButton, (s, v) => s.OutputTouchButton = v),
            nameof(DS4State.Capture) => (s => s.Capture, (s, v) => s.Capture = v),
            nameof(DS4State.SideL) => (s => s.SideL, (s, v) => s.SideL = v),
            nameof(DS4State.SideR) => (s => s.SideR, (s, v) => s.SideR = v),
            nameof(DS4State.FnL) => (s => s.FnL, (s, v) => s.FnL = v),
            nameof(DS4State.FnR) => (s => s.FnR, (s, v) => s.FnR = v),
            nameof(DS4State.BLP) => (s => s.BLP, (s, v) => s.BLP = v),
            nameof(DS4State.BRP) => (s => s.BRP, (s, v) => s.BRP = v),
            _ => CompileFieldAccessors(name),
        };
    }

    private static (Func<DS4State, bool> Getter, Action<DS4State, bool> Setter) CompileFieldAccessors(string name)
    {
        FieldInfo field = typeof(DS4State).GetField(name, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new ArgumentException($"Unknown DS4State field: {name}", nameof(name));

        var targetParam = Expression.Parameter(typeof(DS4State), "state");
        var valueParam = Expression.Parameter(typeof(bool), "value");
        var fieldExpr = Expression.Field(targetParam, field);

        var getter = Expression.Lambda<Func<DS4State, bool>>(fieldExpr, targetParam).Compile();
        var setter = Expression.Lambda<Action<DS4State, bool>>(Expression.Assign(fieldExpr, valueParam), targetParam, valueParam).Compile();
        return (getter, setter);
    }

    private readonly struct DebouncerEntry(
        string name,
        Func<DS4State, bool> getter,
        Action<DS4State, bool> setter,
        DebouncerInstance instance)
    {
        public readonly string Name = name;
        public readonly Func<DS4State, bool> Getter = getter;
        public readonly Action<DS4State, bool> Setter = setter;
        public readonly DebouncerInstance Instance = instance;
    }

    private class DebouncerInstance(TimeSpan duration)
    {
        private bool _previousState;
        private bool _currentlyDebouncing;
        private DateTime _debounceStartTime;

        public TimeSpan Duration { get; set; } = duration;

        /// <summary>
        ///     Processes the input and applies debouncing if required.
        /// </summary>
        /// <param name="input"><c>bool</c> indicating the state of the button</param>
        /// <param name="timestamp">Current timestamp in <c>DateTime.Ticks</c></param>
        /// <returns>Processed input with debouncing applied</returns>
        public bool ProcessInput(bool input, DateTime timestamp)
        {
            if (_currentlyDebouncing)
            {
                return Debounce(input, timestamp);
            }

            if (_previousState != input)
            {
                StartDebouncing(input, timestamp);
                return true;
            }

            _previousState = input;
            return input;
        }

        private void StartDebouncing(bool input, DateTime timestamp)
        {
            _currentlyDebouncing = true;
            _debounceStartTime = timestamp;
            Debounce(input, timestamp);
        }

        private void StopDebouncing()
        {
            _currentlyDebouncing = false;
        }

        private bool Debounce(bool reading, DateTime timestamp)
        {

            // if the duration hasn't been reached yet, we return true as if the button was pressed all this time
            var span = timestamp - _debounceStartTime;
            if (span.TotalMilliseconds < Duration.TotalMilliseconds) return true;

            StopDebouncing();
            return reading;
        }
    }
}
