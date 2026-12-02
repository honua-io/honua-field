// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Android.App;
using Android.Content;
using Android.Runtime;
#if !HONUA_FIELD_MAPVIEW
using Honua.Field.App.Maps;
using Microsoft.Extensions.DependencyInjection;
#endif

namespace Honua.Field.App;

[Application]
public class MainApplication : MauiApplication
{
	public MainApplication(IntPtr handle, JniHandleOwnership ownership)
		: base(handle, ownership)
	{
	}

	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

#if !HONUA_FIELD_MAPVIEW
	public override void OnTrimMemory(TrimMemory level)
	{
		base.OnTrimMemory(level);
		if (level >= TrimMemory.UiHidden)
		{
			IPlatformApplication.Current?.Services?.GetService<CompatibilityRasterTiles>()?.Clear();
		}
	}
#endif
}
