#include "TA/UI/Widgets.hpp"

#include "TA/UI/ImageCache.hpp"

#include "TMPro/FontStyles.hpp"
#include "TMPro/TextAlignmentOptions.hpp"
#include "TMPro/TextOverflowModes.hpp"

#include "reactive/beatsaber/BeatSaberResources.hpp"
#include "reactive/beatsaber/GameResources.hpp"
#include "reactive/beatsaber/Spinner.hpp"
#include "reactive/components/ComponentExtensions.hpp"

#include <algorithm>

using namespace reactive;
using namespace reactive::beatsaber;

namespace TA::UI {
    namespace {
        // Measuring against this is the same as not constraining that axis
        constexpr float kUnbounded = 10000.0f;

        LabelProps withDefaults(LabelProps props, float size, UnityEngine::Color color, bool wrap) {
            if (!props.fontSize && !props.sFontSize) props.fontSize = size;
            if (!props.color && !props.sColor) props.color = color;
            if (!props.alignment && !props.sAlignment) props.alignment = TMPro::TextAlignmentOptions::Left;
            if (!props.enableWrapping && !props.sEnableWrapping) props.enableWrapping = wrap;
            if (!props.richText && !props.sRichText) props.richText = true;
            if (!props.overflow && !props.sOverflow) props.overflow = wrap ? TMPro::TextOverflowModes::Overflow : TMPro::TextOverflowModes::Ellipsis;
            // text may shrink to fit its row, it never pushes its container wider
            if (!props.flexItem.flexShrink) props.flexItem.flexShrink = 1.0f;
            return props;
        }
    }

    UnityEngine::Vector2 Text::Measure(float width, MeasureMode widthMode, float height, MeasureMode heightMode) {
        auto* text = WrappedText();
        if (!text) return {0.0f, 0.0f};

        auto available = widthMode == MeasureMode::Undefined ? kUnbounded : std::max(0.0f, width);
        auto preferred = text->GetPreferredValues(available, kUnbounded);

        auto w = preferred.x;
        auto h = preferred.y;
        if (widthMode == MeasureMode::Exactly) w = width;
        else if (widthMode == MeasureMode::AtMost) w = std::min(w, width);
        if (heightMode == MeasureMode::Exactly) h = height;
        else if (heightMode == MeasureMode::AtMost) h = std::min(h, height);
        return {w, h};
    }

    namespace Style {
        LabelProps Title(LabelProps props) {
            if (!props.fontStyle && !props.sFontStyle) props.fontStyle = TMPro::FontStyles::Bold;
            return withDefaults(std::move(props), Theme::kTitleSize, Theme::kText, false);
        }

        LabelProps Heading(LabelProps props) {
            return withDefaults(std::move(props), Theme::kHeadingSize, Theme::kText, true);
        }

        LabelProps Body(LabelProps props) {
            return withDefaults(std::move(props), Theme::kBodySize, Theme::kTextSecondary, true);
        }

        LabelProps Caption(LabelProps props) {
            return withDefaults(std::move(props), Theme::kCaptionSize, Theme::kTextMuted, true);
        }

        LabelProps SingleLine(LabelProps props) {
            return withDefaults(std::move(props), Theme::kBodySize, Theme::kText, false);
        }
    }

    UnityEngine::Sprite* RoundedSprite() {
        auto* sprites = Sprites();
        return sprites ? static_cast<UnityEngine::Sprite*>(sprites->background) : nullptr;
    }

    RemoteImage::RemoteImage(RemoteImageProps const& props) : Image(ImageProps{
        .flexItem = props.flexItem,
        .enabled = props.enabled,
        .sEnabled = props.sEnabled,
        .withinLayoutIfDisabled = props.withinLayoutIfDisabled,
        .name = props.name,
    }) {
        ShowPlaceholder();
        BindProp(props.url, props.sUrl, [this](std::string const& url) { SetUrl(url); });
    }

    void RemoteImage::OnInitialize() {
        // The cache is about to destroy every sprite, so let go of ours and load again when next given a url
        BindState<int>(ImageCache::Generation(), [this](int const&) {
            _url.clear();
            ShowPlaceholder();
        }, true);
    }

    void RemoteImage::ShowPlaceholder() {
        SetSprite(RoundedSprite());
        SetPreserveAspect(false);
        SetPixelsPerUnit(10.0f);
        SetColor(Theme::kPlaceholder);
    }

    void RemoteImage::SetUrl(std::string url) {
        if (url == _url) return;
        _url = std::move(url);
        ShowPlaceholder();
        Request();
    }

    void RemoteImage::Request() {
        if (_url.empty()) return;
        ImageCache::Load(_url, [this, lifetime = LifetimeToken(), url = _url](UnityEngine::Sprite* sprite) {
            if (lifetime.expired() || url != _url || !sprite) return;
            SetSprite(sprite);
            SetImageType(UnityEngine::UI::Image::Type::Simple);
            SetPreserveAspect(true);
            SetColor(Theme::kText);
        });
    }

    namespace {
        BackgroundProps toBackground(CardProps const& props) {
            BackgroundProps background;
            background.flexController = props.flexController;
            background.flexItem = props.flexItem;
            background.enabled = props.enabled;
            background.sEnabled = props.sEnabled;
            background.withinLayoutIfDisabled = props.withinLayoutIfDisabled;
            background.name = props.name;
            background.children = props.children;
            background.sprite = RoundedSprite();
            background.pixelsPerUnit = 10.0f;
            background.color = props.color.value_or(Theme::kCard);
            return background;
        }
    }

    Card::Card(CardProps const& props) : Background(toBackground(props)), _onClick(props.onClick) {
        auto base = props.color.value_or(Theme::kCard);
        auto clickable = static_cast<bool>(_onClick);

        _hovered = Remember(false);
        _selected = Remember(props.selected.value_or(false));
        if (props.sSelected) {
            BindState<bool>(props.sSelected.state, [selected = _selected](bool const& value) { selected->SetValue(value); }, props.sSelected.lazy);
        }

        _animatedColor = RememberAnimated(base, ms(120.0f), AnimationCurve::EaseOutCubic());
        auto target = RememberDerived(_hovered, _selected, [base, clickable](bool hovered, bool selected) {
            if (selected) return hovered && clickable ? Theme::kCardSelectedHover : Theme::kCardSelected;
            if (hovered && clickable) return Theme::kCardHover;
            return base;
        });
        BindState<UnityEngine::Color>(target, [animated = _animatedColor](UnityEngine::Color const& color) { animated->SetTargetValue(color); });
        BindState<UnityEngine::Color>(_animatedColor, [this](UnityEngine::Color const& color) { SetColor(color); });

        if (!clickable) return;
        WithPointerEvents({
            .onEnter = [this] { _hovered->SetValue(true); },
            .onLeave = [this] { _hovered->SetValue(false); },
            .onDown = [this] {
                RaiseButtonClickSignal();
                // copied, a click can replace this card's handler
                auto onClick = _onClick;
                if (onClick) onClick();
            },
        });
    }

    Layout* Spacer() {
        return new Layout({.flexItem = {.flexGrow = 1.0f}});
    }

    namespace {
        IReactiveComponent* pill(LabelProps label, UnityEngine::Color color, StateBinding<bool> visible) {
            label.flexItem.flexShrink = 0.0f;
            label.fontSize = Theme::kSmallSize;
            label.color = color;
            return new Background({
                .flexController = {
                    .justifyContent = Justify::Center,
                    .alignItems = Align::Center,
                    .padding = {.top = 0.5f, .bottom = 0.5f, .left = 1.8f, .right = 1.8f},
                },
                .flexItem = {.flexShrink = 0.0f, .alignSelf = Align::Center},
                .sEnabled = visible,
                .children = {new Text(Style::SingleLine(std::move(label)))},
                .sprite = RoundedSprite(),
                .color = Theme::WithAlpha(color, 0.16f),
                .pixelsPerUnit = 20.0f,
            });
        }
    }

    IReactiveComponent* Pill(std::string text, UnityEngine::Color color, StateBinding<bool> visible) {
        return pill({.text = std::move(text)}, color, std::move(visible));
    }

    IReactiveComponent* Pill(StateBinding<std::string> text, UnityEngine::Color color, StateBinding<bool> visible) {
        return pill({.sText = std::move(text)}, color, std::move(visible));
    }

    BsTextButton* Button(std::string text, std::function<void()> onClick, ButtonOptions options) {
        BsTextButtonProps props{
            .flexItem = {.size = {.x = options.width, .y = Theme::kButtonHeight}, .flexShrink = 0.0f},
            .sEnabled = options.visible,
            .onClick = std::move(onClick),
            .sInteractable = options.interactable,
            .text = std::move(text),
            .fontSize = 3.4f,
        };
        if (options.primary) props.colors = Theme::PrimaryButtonColors();
        return new BsTextButton(props);
    }

    IReactiveComponent* Spinner(StateBinding<bool> visible, float size) {
        auto* sprites = Sprites();
        return new reactive::beatsaber::Spinner({
            .flexItem = {.size = {.x = size, .y = size}, .flexShrink = 0.0f},
            .sEnabled = visible,
            .image = {
                .sprite = sprites ? static_cast<UnityEngine::Sprite*>(sprites->spinnerIcon) : nullptr,
                .color = Theme::kAccent,
            },
            .rotationSpeed = 240.0f,
        });
    }
}
