// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics;

namespace Silverback.Messaging.Diagnostics;

// Temporarily sets the current activity, so that the logs written from a thread the activity didn't flow to (e.g. the one delivering the
// broker acknowledgment) are still correlated with it. The activity must not be stopped yet, otherwise it cannot be set as current.
internal readonly struct CurrentActivityScope : IDisposable
{
    private readonly CurrentActivitySnapshot _previousSnapshot;

    private readonly bool _isSwapped;

    private CurrentActivityScope(CurrentActivitySnapshot previousSnapshot)
    {
        _previousSnapshot = previousSnapshot;
        _isSwapped = true;
    }

    public static CurrentActivityScope Enter(Activity? activity)
    {
        if (activity == null || activity == Activity.Current)
            return default;

        CurrentActivitySnapshot previousSnapshot = CurrentActivitySnapshot.Capture();
        Activity.Current = activity;
        return new CurrentActivityScope(previousSnapshot);
    }

    public void Dispose()
    {
        if (_isSwapped)
            _previousSnapshot.Restore();
    }
}
