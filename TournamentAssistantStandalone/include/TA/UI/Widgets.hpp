#pragma once

#include "TA/UI/Theme.hpp"

#include "reactive/ReactiveComponent.hpp"
#include "reactive/beatsaber/Background.hpp"
#include "reactive/beatsaber/BsTextButton.hpp"
#include "reactive/beatsaber/Image.hpp"
#include "reactive/beatsaber/Label.hpp"
#include "reactive/layout/Layout.hpp"

#include <functional>
#include <string>

// Small building blocks shared by every TournamentAssistant page
namespace TA::UI {
    // A Label that measures itself at the width it's given, so wrapped text takes the height it needs and
    // single-line text can be cut off with an ellipsis instead of spilling out of its row
    class Text : public reactive::beatsaber::Label {
    public:
        using Label::Label;

        UnityEngine::Vector2 Measure(float width, reactive::MeasureMode widthMode, float height, reactive::MeasureMode heightMode) override;
    };

    // Text presets. Each fills only what the caller left unset
    namespace Style {
        reactive::beatsaber::LabelProps Title(reactive::beatsaber::LabelProps props);
        reactive::beatsaber::LabelProps Heading(reactive::beatsaber::LabelProps props);
        reactive::beatsaber::LabelProps Body(reactive::beatsaber::LabelProps props);
        reactive::beatsaber::LabelProps Caption(reactive::beatsaber::LabelProps props);
        // one line, cut off with an ellipsis
        reactive::beatsaber::LabelProps SingleLine(reactive::beatsaber::LabelProps props);
    }

    struct RemoteImageProps {
        REACTIVE_ITEM_PROPS;
        REACTIVE_PROP(std::string, url, sUrl);
    };

    // An image loaded through ImageCache. Shows a soft placeholder until it arrives, or if it fails
    class RemoteImage : public reactive::beatsaber::Image {
    public:
        explicit RemoteImage(RemoteImageProps const& props);

        void SetUrl(std::string url);

    protected:
        void OnInitialize() override;

    private:
        std::string _url;
        void ShowPlaceholder();
        void Request();
    };

    struct CardProps {
        REACTIVE_LAYOUT_PROPS;
        std::function<void()> onClick;
        REACTIVE_PROP(bool, selected, sSelected);
        std::optional<UnityEngine::Color> color;
    };

    // A rounded surface. With onClick it highlights on hover and plays the game's click sound
    class Card : public reactive::beatsaber::Background {
    public:
        explicit Card(CardProps const& props);

    private:
        std::function<void()> _onClick;
        std::shared_ptr<reactive::State<bool>> _hovered;
        std::shared_ptr<reactive::State<bool>> _selected;
        std::shared_ptr<reactive::AnimatedState<UnityEngine::Color>> _animatedColor;
    };

    // The rounded sprite every surface uses, null until the game has loaded Reactive's bundle
    UnityEngine::Sprite* RoundedSprite();

    // Flexible empty space
    reactive::Layout* Spacer();

    // A small rounded label, for counts and states
    reactive::IReactiveComponent* Pill(std::string text, UnityEngine::Color color, reactive::StateBinding<bool> visible = {});
    reactive::IReactiveComponent* Pill(reactive::StateBinding<std::string> text, UnityEngine::Color color, reactive::StateBinding<bool> visible = {});

    struct ButtonOptions {
        float width = 26.0f;
        bool primary = false;
        reactive::StateBinding<bool> interactable{};
        reactive::StateBinding<bool> visible{};
    };

    reactive::beatsaber::BsTextButton* Button(std::string text, std::function<void()> onClick, ButtonOptions options = {});

    // A spinning loading indicator
    reactive::IReactiveComponent* Spinner(reactive::StateBinding<bool> visible = {}, float size = 7.0f);
}
