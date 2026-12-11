local wezterm = require("wezterm")

local config = wezterm.config_builder()

config.colors = {
  background = "#1e222a", -- Soft deep charcoal
  foreground = "#e6e8eb", -- Off-white/light gray
  
  cursor_bg = "#87afdf",  -- Desaturated sky blue cursor
  cursor_fg = "#1e222a",
  
  selection_bg = "#2e3842", -- Muted contrast layer for selections
  selection_fg = "#e6e8eb",
  -- Standard terminal colors (ANSI) mapped to your soft palette
  ansi = {
    "#1e222a", -- Black
    "#d7875f", -- Red (Mapped to your Terracotta Orange for lower stress)
    "#87af87", -- Green (Muted sage)
    "#dfaf87", -- Yellow (Warm ochre)
    "#87afdf", -- Blue (Desaturated sky)
    "#6c7a89", -- Magenta (Mapped to your mid-gray to prevent rainbow fatigue)
    "#87afdf", -- Cyan (Mapped to blue)
    "#e6e8eb", -- White
  },
  
  -- Bright variants
  brights = {
    "#6c7a89", -- Bright Black (Mapped to your comment gray)
    "#d7875f",
    "#87af87",
    "#dfaf87",
    "#87afdf",
    "#6c7a89",
    "#87afdf",
    "#e6e8eb",
  }
}

config.font = wezterm.font("Hack Nerd Font")
config.font_size = 15.0
config.window_background_opacity = 0.8
config.win32_system_backdrop = 'Acrylic'
config.hide_tab_bar_if_only_one_tab = true
config.window_decorations = "RESIZE"

-- Windows auto-tiler:
-- Primary monitor: Right half -> Left half (whichever side doesn't already have a terminal)
-- Secondary monitor (or primary fallback): Quarters in order TR -> TL -> BL -> BR
if wezterm.target_triple:find("windows") then
  local tiler_dir = wezterm.home_dir .. "\\.config\\wezterm"
  local tiler_exe = tiler_dir .. "\\wezterm-tiler.exe"

  local function find_tiler_src()
    local candidates = {
      wezterm.GLOBAL.wezterm_tiler_src,
      wezterm.config_dir .. "\\wezterm-tiler.cs",
      tiler_dir .. "\\wezterm-tiler.cs",
    }
    for _, path in ipairs(candidates) do
      if path then
        local f = io.open(path, "rb")
        if f then
          f:close()
          return path
        end
      end
    end
    return nil
  end

  local function ensure_tiler_built()
    local f = io.open(tiler_exe, "rb")
    if f then
      f:close()
      return true
    end
    local src = find_tiler_src()
    if not src then
      return false
    end
    local csc = "C:\\Windows\\Microsoft.NET\\Framework64\\v4.0.30319\\csc.exe"
    wezterm.run_child_process({ "cmd.exe", "/C", "if", "not", "exist", tiler_dir, "mkdir", tiler_dir })
    local ok = wezterm.run_child_process({
      csc, "/nologo", "/optimize", "/target:winexe",
      "/out:" .. tiler_exe, src,
    })
    return ok
  end

  wezterm.GLOBAL.auto_tiled_windows = wezterm.GLOBAL.auto_tiled_windows or {}

  wezterm.on("window-config-reloaded", function(window, _pane)
    local id = tostring(window:window_id())
    if wezterm.GLOBAL.auto_tiled_windows[id] then
      return
    end
    wezterm.GLOBAL.auto_tiled_windows[id] = true
    if ensure_tiler_built() then
      wezterm.background_child_process({ tiler_exe })
    end
  end)
end

return config
